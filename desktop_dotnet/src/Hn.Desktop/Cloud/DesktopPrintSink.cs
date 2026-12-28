using Hn.Cloud;
using Hn.Desktop.ViewModels;
using System.IO;
using System.Windows.Media.Imaging;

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
    private readonly Func<string>? _dataDirectoryAccessor;

    public DesktopPrintSink(Func<ICloudPrintRuntime?> runtimeAccessor, Action<string> log, Func<string>? dataDirectoryAccessor = null)
    {
        _runtimeAccessor = runtimeAccessor ?? throw new ArgumentNullException(nameof(runtimeAccessor));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dataDirectoryAccessor = dataDirectoryAccessor;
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
                    if (!string.IsNullOrWhiteSpace(printEvent.RemedyId) || printEvent.Remedy is not null)
                    {
                        _log($"打印未完成但已入补救台账（{printEvent.RemedyId}）：暂不提交云端失败回执，等待补救台账显式作废或补打第 2 趟成功。");
                    }
                    else
                    {
                        await HandleFailedAsync(printEvent, printEvent.Error ?? "打印失败", cancellationToken).ConfigureAwait(false);
                    }
                    break;
                case PrintSprintEventKind.Skipped:
                    // 硬规矩 13：跳过/关窗只入补救台账并记日志——不报 print_fail、不报 print_success。
                    _log($"手动双面已跳过/关窗（{printEvent.RemedyId}）：已入补救台账，等待操作员显式作废或补打第 2 趟；不提交云端失败回执。");
                    break;
                case PrintSprintEventKind.Queued:
                    _log($"打印排队：{printEvent.Job.DisplayName}（队列 #{printEvent.QueueId}）等待操作员显式续打，未调用打印机。");
                    break;
                case PrintSprintEventKind.RemedyAbandoned:
                    await HandleRemedyAbandonedAsync(printEvent, cancellationToken).ConfigureAwait(false);
                    break;
                case PrintSprintEventKind.RemedyReprintCompleted:
                    await HandleRemedyReprintCompletedAsync(printEvent, cancellationToken).ConfigureAwait(false);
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
                // 与 Python/后端 on_print_success 的 _sync_subtask_config 一致：duplex 只发 effective "on"/"off"；
                // "manual" 不是后端认可的值（会被忽略，账面仍是原值）。手动双面真正打完两趟 = 双面成品 → "on"；
                // 单面或单页硬闸门降级的 plan.Mode=simplex → "off"。
                var duplex = string.Equals(plan?.Mode, "auto", StringComparison.Ordinal) || string.Equals(plan?.Mode, "manual", StringComparison.Ordinal) ? "on" : "off";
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

        if (printEvent.ThumbnailPng is not { Length: > 0 } thumbnail)
        {
            if (printEvent.ThumbnailPng is null) _log("缩略图：未生成 PNG，跳过回传。");
            return;
        }

        // 后端 /api/local/file_thumb 与 /api/local/order_thumb 只收 JPEG / WebP（Python 桌面传 webp/jpeg）。
        // 本机打印管线产出 PNG；上传前在进程内转成 JPEG（白底缩略图），不再把 PNG 原样发给后端吃 400。
        var jpegThumbnail = TryConvertPngToJpeg(thumbnail, _log);
        if (jpegThumbnail is null)
        {
            _log("缩略图：PNG 转 JPEG 失败，跳过云端回传。");
            return;
        }

        if (!string.IsNullOrWhiteSpace(job.CloudFileId) && runtime is not null)
        {
            var cloudResult = await runtime.UploadCloudThumbAsync(job.CloudFileId!, 1, "z", "jpeg", jpegThumbnail, job.MdEngine, cancellationToken).ConfigureAwait(false);
            _log(cloudResult.Success ? $"云端文件缩略图已回传：{job.DisplayName}" : $"云端文件缩略图回传失败：{cloudResult.Error}");
        }

        // 硬规矩 16：按 LocalOrderThumbnailKey(OrderNumber, DisplayName) 落本地 order_thumbs/ 供离线结算预览，
        // 并在云端就绪时同步回传 /api/local/order_thumb。
        if (!string.IsNullOrWhiteSpace(job.OrderNumber))
        {
            try
            {
                var key = LocalOrderThumbnailKey.Create(job.OrderNumber!, job.DisplayName);
                TrySaveLocalOrderThumbnail(key, jpegThumbnail);
                if (runtime is not null)
                {
                    var localResult = await runtime.UploadLocalOrderThumbAsync(key.OrderNumber, key.FileName, 1, "jpeg", jpegThumbnail, cancellationToken).ConfigureAwait(false);
                    _log(localResult.Success ? $"本地单缩略图已回传：{key.FileName}（键={key.OrderNumber},{key.FileNameMd5}）" : $"本地单缩略图回传失败：{localResult.Error}");
                }
            }
            catch (ArgumentException exception)
            {
                _log("本地单缩略图键无效，未上传：" + exception.Message);
            }
        }
    }

    private void TrySaveLocalOrderThumbnail(LocalOrderThumbnailKey key, byte[] jpegBytes)
    {
        var dataDir = _dataDirectoryAccessor?.Invoke();
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        try
        {
            var dir = Path.Combine(dataDir, "order_thumbs", key.OrderNumber);
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, $"{key.FileNameMd5}_p1.jpg");
            File.WriteAllBytes(filePath, jpegBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    /// <summary>把打印管线的 PNG 缩略图转成 JPEG（质量 82）；透明像素由编码器落在白底上。失败返回 null。</summary>
    internal static byte[]? TryConvertPngToJpeg(byte[] png, Action<string>? log = null)
    {
        try
        {
            using var input = new MemoryStream(png, writable: false);
            var source = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
            var frame = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgr24, null, 0);
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException or IOException
            or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or System.Runtime.InteropServices.ExternalException)
        {
            log?.Invoke("缩略图 PNG→JPEG 转码异常：" + exception.Message);
            return null;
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

    private async Task HandleRemedyAbandonedAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken)
    {
        var record = printEvent.Remedy;
        if (record is null) return;
        var item = record.Items.FirstOrDefault(entry => entry.TaskId > 0);
        if (item is null)
        {
            _log($"补救台账已作废：{record.Id}（无云端任务，不提交失败回执）。");
            return;
        }

        var runtime = _runtimeAccessor();
        if (runtime is null)
        {
            _log($"补救台账已作废：{record.Id}；云端运行时未就绪，未发送任务 #{item.TaskId} 的失败回执。");
            return;
        }

        var error = string.IsNullOrWhiteSpace(printEvent.Error) ? "补救台账显式作废" : "补救台账显式作废：" + printEvent.Error;
        var submission = await runtime.ReportTaskFailureUncheckedAsync(item.TaskId, error, cancellationToken).ConfigureAwait(false);
        _log($"补救台账 {record.Id} 作废：已提交任务 #{item.TaskId} 失败回执（{submission.Result}）。");
    }

    private async Task HandleRemedyReprintCompletedAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken)
    {
        var record = printEvent.Remedy;
        if (record is null) return;
        var item = record.Items.FirstOrDefault(entry => entry.TaskId > 0);
        if (item is null)
        {
            _log($"补救台账补打第 2 趟成功：{record.Id}（无云端任务，不提交成功回执）。");
            return;
        }

        var runtime = _runtimeAccessor();
        if (runtime is null)
        {
            _log($"补救台账 {record.Id} 补打第 2 趟成功，但云端运行时未就绪，未发送任务 #{item.TaskId} 的成功回执。");
            return;
        }

        var data = new CloudTaskSuccessData(
            Copies: Math.Max(1, item.Copies),
            Duplex: "on",
            PageRange: item.PageRange ?? "",
            PageCount: item.PageCount > 0 ? item.PageCount : record.TotalSides,
            OwnerName: string.IsNullOrWhiteSpace(item.OwnerName) ? null : item.OwnerName,
            IsAdminPrint: item.IsAdminPrint);
        var submission = await runtime.ReportTaskSuccessUncheckedAsync(item.TaskId, data, cancellationToken).ConfigureAwait(false);
        _log($"补救台账 {record.Id} 补打第 2 趟成功：已提交任务 #{item.TaskId} 成功回执（{submission.Result}）。");
    }
}
