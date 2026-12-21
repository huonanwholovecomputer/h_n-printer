using Hn.Cloud;
using Hn.Desktop.ViewModels;

namespace Hn.Desktop.Cloud;

/// <summary>
/// 主窗口打印 → 云端回执 / 缩略图上传适配器：
///   · Printed：若有 CloudTaskId，构造实际打印配置 CloudTaskSuccessData（不携带/不改写订单 source，硬规矩 5）调 CompleteTaskAsync；
///     回执返回 SentPendingAck/QueuedOffline 或 null（已终态）都写日志；随后对云端文件（CloudFileId）上传 z 档 PNG，
///     有订单号时按 LocalOrderThumbnailKey.Create(OrderNumber, DisplayName) 上传本地单缩略图（硬规矩 16，只用展示名）；
///   · Failed / Skipped：有 CloudTaskId 时调 FailTaskAsync（离线自动进 outbox；403 自愈由 CloudDesktopRuntime 内部保持）；
///   · 未配置云端/运行时为空时只记录日志，不伪造成功；上传失败只记录，不反写打印状态；
///   · 所有网络异常在此捕获转日志，绝不让 UI 线程/状态机崩。
/// </summary>
public sealed class DesktopPrintSink : IPrintSprintSink
{
    private readonly Func<ICloudPrintRuntime?> _runtimeAccessor;
    private readonly Action<string> _log;

    public DesktopPrintSink(Func<ICloudPrintRuntime?> runtimeAccessor, Action<string> log)
    {
        _runtimeAccessor = runtimeAccessor ?? throw new ArgumentNullException(nameof(runtimeAccessor));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            switch (printEvent.Kind)
            {
                case PrintSprintEventKind.Printed:
                    await HandlePrintedAsync(printEvent, cancellationToken).ConfigureAwait(false);
                    break;
                case PrintSprintEventKind.Failed:
                    await HandleFailedAsync(printEvent, printEvent.Error ?? "打印失败", cancellationToken).ConfigureAwait(false);
                    break;
                case PrintSprintEventKind.Skipped:
                    await HandleFailedAsync(printEvent, printEvent.Error ?? "手动双面已跳过，已入补救台账", cancellationToken).ConfigureAwait(false);
                    break;
                case PrintSprintEventKind.Queued:
                    _log($"打印排队：{printEvent.Job.DisplayName}（队列 #{printEvent.QueueId}）等待操作员显式续打，未调用打印机。");
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log("打印回执/缩略图处理异常：" + exception.Message);
        }
    }

    private async Task HandlePrintedAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken)
    {
        var job = printEvent.Job;
        var runtime = _runtimeAccessor();
        if (job.CloudTaskId is int taskId)
        {
            if (runtime is null)
            {
                _log($"云端回执未发送：任务 #{taskId} 完成，但云端运行时未就绪（未伪造成功回执）。");
            }
            else
            {
                var plan = printEvent.Plan;
                var duplex = plan?.Mode == "manual" ? "manual" : plan?.Mode == "auto" ? "on" : plan?.SingleJob?.Duplex == "on" ? "on" : "off";
                var data = new CloudTaskSuccessData(
                    Copies: job.Copies,
                    Duplex: duplex,
                    PageRange: job.PageRange,
                    PageCount: job.Pages.Count,
                    OwnerName: string.IsNullOrWhiteSpace(job.OwnerName) ? null : job.OwnerName,
                    IsAdminPrint: job.IsAdminPrint);
                var submission = await runtime.CompleteTaskAsync(taskId, data, cancellationToken).ConfigureAwait(false);
                _log(submission is null
                    ? $"云端回执：任务 #{taskId} 已是终态，未重复提交。"
                    : $"云端回执已提交：任务 #{taskId}（{submission.Result}）");
            }
        }

        if (printEvent.ThumbnailPng is not { Length: > 0 } thumbnail || runtime is null)
        {
            if (printEvent.ThumbnailPng is null) _log("缩略图：未生成 PNG，跳过回传。");
            return;
        }

        if (!string.IsNullOrWhiteSpace(job.CloudFileId) && runtime is not null)
        {
            var cloudResult = await runtime.UploadCloudThumbAsync(job.CloudFileId!, 1, "z", "png", thumbnail, cancellationToken).ConfigureAwait(false);
            _log(cloudResult.Success ? $"云端文件缩略图已回传：{job.DisplayName}" : $"云端文件缩略图回传失败：{cloudResult.Error}");
        }

        if (!string.IsNullOrWhiteSpace(job.OrderNumber) && runtime is not null)
        {
            try
            {
                var key = LocalOrderThumbnailKey.Create(job.OrderNumber!, job.DisplayName);
                var localResult = await runtime.UploadLocalOrderThumbAsync(key.OrderNumber, key.FileName, 1, "png", thumbnail, cancellationToken).ConfigureAwait(false);
                _log(localResult.Success ? $"本地单缩略图已回传：{key.FileName}（键={key.OrderNumber},{key.FileNameMd5}）" : $"本地单缩略图回传失败：{localResult.Error}");
            }
            catch (ArgumentException exception)
            {
                _log("本地单缩略图键无效，未上传：" + exception.Message);
            }
        }
    }

    private async Task HandleFailedAsync(PrintSprintEvent printEvent, string error, CancellationToken cancellationToken)
    {
        var runtime = _runtimeAccessor();
        if (printEvent.Job.CloudTaskId is not int taskId) return;
        if (runtime is null)
        {
            _log($"云端失败回执未发送：任务 #{taskId}，原因：{error}（云端运行时未就绪）。");
            return;
        }

        var submission = await runtime.FailTaskAsync(taskId, error, cancellationToken).ConfigureAwait(false);
        _log(submission is null ? $"云端失败回执：任务 #{taskId} 已是终态。" : $"云端失败回执已提交：任务 #{taskId}（{submission.Result}）");
    }
}
