namespace Hn.Cloud;

/// <summary>
/// 主窗口打印闭环所需的云运行时能力（CloudDesktopRuntime 实现；测试可用假实现注入）：
/// 打印成功 CompleteTaskAsync / 失败 FailTaskAsync（均不修改订单 source），以及云端/本地单缩略图回传。
/// </summary>
public interface ICloudPrintRuntime
{
    Task<CloudReportSubmission?> CompleteTaskAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default);
    Task<CloudReportSubmission?> FailTaskAsync(int taskId, string error, CancellationToken cancellationToken = default);
    /// <summary>补救台账/离线续报等场景：任务可能不在本次运行时 inbox（重启后），直接按 task_id 发送或写离线 outbox。</summary>
    Task<CloudReportSubmission> ReportTaskSuccessUncheckedAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default);
    Task<CloudReportSubmission> ReportTaskFailureUncheckedAsync(int taskId, string error, CancellationToken cancellationToken = default);
    Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, CancellationToken cancellationToken = default);
    Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, string engine, CancellationToken cancellationToken = default)
        => UploadCloudThumbAsync(fileId, page, size, fmt, data, cancellationToken);
    Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default);
}
