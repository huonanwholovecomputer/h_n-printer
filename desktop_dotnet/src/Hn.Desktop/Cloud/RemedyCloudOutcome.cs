using System.IO;
using Hn.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.ViewModels;
using Hn.Persistence;

namespace Hn.Desktop.Cloud;

/// <summary>
/// 补救台账唯一允许影响云端任务状态的桥（硬规矩 13）：
///   · 跳过/关窗/手动打印失败入台账时绝不报云端失败或成功；
///   · 只有补救台账显式作废（AbandonAndReportAsync → state=abandoned）才按记录里的 task_id 发 print_fail；
///   · 只有补打第 2 趟成功并 Resolve（ReportResolvedAsync → state=resolved）才按实际配置发 print_success（duplex="on"）；
///   · 记录原本没有云端 task_id 时只记日志不发网络；运行时未配置只记日志，不伪造已报。
/// </summary>
internal static class RemedyCloudOutcome
{
    public static async Task<DuplexRemedyRecord?> AbandonAndReportAsync(string stateDirectory, string remedyId, string note = "", ICloudPrintRuntime? runtime = null, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var ledger = DuplexRemedyLedger.ForConfigDirectory(stateDirectory);
        var existing = ledger.Get(remedyId);
        if (existing is null) return null;
        if (!string.Equals(existing.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal)) return existing;
        var record = ledger.Abandon(remedyId, note);
        if (record is null) return null;
        await NotifyAsync(stateDirectory, record, PrintSprintEventKind.RemedyAbandoned, runtime, log, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public static async Task ReportResolvedAsync(string stateDirectory, DuplexRemedyRecord saved, ICloudPrintRuntime? runtime = null, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(saved.State, DuplexRemedyLedger.StateResolved, StringComparison.Ordinal)) return;
        await NotifyAsync(stateDirectory, saved, PrintSprintEventKind.RemedyReprintCompleted, runtime, log, cancellationToken).ConfigureAwait(false);
    }

    private static async Task NotifyAsync(string stateDirectory, DuplexRemedyRecord record, PrintSprintEventKind kind, ICloudPrintRuntime? injectedRuntime, Action<string>? log, CancellationToken cancellationToken)
    {
        ICloudPrintRuntime? runtime = injectedRuntime;
        CloudDesktopRuntime? owned = null;
        if (runtime is null)
        {
            try
            {
                var document = PrintConfigStore.Read(Path.Combine(stateDirectory, "print_config.json"));
                var options = CloudClientOptions.FromConfig(document.Root, stateDirectory);
                if (options.IsConfigured)
                {
                    owned = new CloudDesktopRuntime(options, stateDirectory);
                    runtime = owned;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
            {
                log?.Invoke("补救台账云端回执：运行时创建失败：" + exception.Message);
            }
        }

        try
        {
            var sink = new DesktopPrintSink(() => runtime, log ?? (_ => { }));
            var job = PrintSprintCoordinator.JobFromRemedy(record);
            var phase = kind == PrintSprintEventKind.RemedyAbandoned ? PrintJobPhase.Skipped : PrintJobPhase.Completed;
            var snapshot = new PrintSprintSnapshot(phase, record.Id, job.DisplayName, true, false, kind == PrintSprintEventKind.RemedyAbandoned, null, record.Id, 0, 0, null, null);
            await sink.HandleAsync(new PrintSprintEvent(kind, job, snapshot, Error: record.LastError, RemedyId: record.Id, Remedy: record), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (owned is not null)
            {
                try { await owned.DisposeAsync().ConfigureAwait(false); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
            }
        }
    }
}
