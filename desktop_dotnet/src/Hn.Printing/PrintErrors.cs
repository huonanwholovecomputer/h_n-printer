namespace Hn.Printing;

/// <summary>
/// 结构化打印错误码（替代 Python 的字符串 marker 前缀；硬红线错误必须原样上抛、严禁降级/换通道重打）。
/// 数值/文案与旧 marker 的对照仅用于日志与迁移期人话提示；调用方按 <see cref="PrintBackendException.Code"/> 分流。
/// </summary>
public static class PrintErrorCodes
{
    /// <summary>已出纸/已开始出纸后失败（旧 Python <c>PARTIAL_MARKER="[部分出纸] "</c>）。</summary>
    public const string PartialMarker = "PARTIAL_MARKER";

    /// <summary>驱动未采纳双面（旧 <c>DUPLEX_UNSUPPORTED_MARKER="[双面不可用] "</c>）。</summary>
    public const string DuplexUnsupportedMarker = "DUPLEX_UNSUPPORTED_MARKER";

    /// <summary>打印机健康闸门硬错误：卡纸/缺纸/门未关/离线等（旧 <c>PRINTER_UNHEALTHY_MARKER="[打印机不可用] "</c>）。</summary>
    public const string PrinterUnhealthyMarker = "PRINTER_UNHEALTHY_MARKER";

    /// <summary>未出纸前的普通打印失败（可人工重试；C# 不做 Sumatra 自动二级兜底）。</summary>
    public const string PrintFailed = "PRINT_FAILED";

    /// <summary>渲染/位图数据非法或缺失。</summary>
    public const string RenderFailed = "RENDER_FAILED";

    /// <summary>调用顺序/状态非法（如未 BeginChunk 就 PrintPage）。</summary>
    public const string InvalidState = "INVALID_STATE";

    /// <summary>操作员取消 / 外部停止。</summary>
    public const string Stopped = "STOPPED";

    /// <summary>真机后端未启用（Phase 1 默认 record-only）。</summary>
    public const string BackendDisabled = "BACKEND_DISABLED";

    public static string LegacyMarkerText(string code) => code switch
    {
        PartialMarker => "[部分出纸] ",
        DuplexUnsupportedMarker => "[双面不可用] ",
        PrinterUnhealthyMarker => "[打印机不可用] ",
        _ => string.Empty,
    };

    /// <summary>硬红线：必须原样上抛、不得走自动降级/重打。</summary>
    public static bool IsHardStop(string code) => code is PartialMarker or DuplexUnsupportedMarker or PrinterUnhealthyMarker;
}

/// <summary>打印后端/编排失败（结构化错误码 + 已出纸/已发面数，供部分出纸记账与 UI 人话映射）。</summary>
public sealed class PrintBackendException : Exception
{
    public PrintBackendException(
        string code,
        string message,
        int pagesEmitted = 0,
        int chunksStarted = 0,
        int? win32Error = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        PagesEmitted = Math.Max(0, pagesEmitted);
        ChunksStarted = Math.Max(0, chunksStarted);
        Win32Error = win32Error;
    }

    public string Code { get; }
    public int PagesEmitted { get; }
    public int ChunksStarted { get; }
    public int? Win32Error { get; }
    public bool IsHardStop => PrintErrorCodes.IsHardStop(Code);
    public bool PartialOutput => PagesEmitted > 0 || Code == PrintErrorCodes.PartialMarker;
}
