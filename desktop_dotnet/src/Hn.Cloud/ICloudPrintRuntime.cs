namespace Hn.Cloud;

/// <summary>
/// 主窗口打印闭环所需的云运行时能力（CloudDesktopRuntime 实现；测试可用假实现注入）：
/// 打印成功 CompleteTaskAsync / 失败 FailTaskAsync（均不修改订单 source），以及云端/本地单缩略图回传。
/// </summary>
public interface ICloudPrintRuntime
{
    Task<CloudReportSubmission?> CompleteTaskAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default);
    Task<CloudReportSubmission?> FailTaskAsync(int taskId, string error, CancellationToken cancellationToken = default);
    Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, CancellationToken cancellationToken = default);
    Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default);
}
