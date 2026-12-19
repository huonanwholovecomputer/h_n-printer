using System.IO;
using Hn.Core.Interaction;
using Hn.Desktop.ViewModels;
using Hn.Printing;
using Hn.Printing.ManualDuplex;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--print-worker-probe</c>：产品进程内验证 WPF/ViewModels PrintWorker 手动双面接线（RecordOnly，不出纸）。
/// 走真实 ManualDuplexPrintController → ChunkedPrintOrchestrator → RecordOnlyBackend，
/// 证明 Continue 前 RunPass2 被拒、点击后两趟完成且共记录 4 面；不调用任何打印机 API。
/// </summary>
public static class PrintWorkerProbeCommand
{
    public static int Run(TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        try
        {
            var job1 = new PrintJobSpec { JobName = "probe-p1", PrinterName = "record-only", SplitAllowed = false, ChunkPauseMs = 0 };
            var job2 = new PrintJobSpec { JobName = "probe-p2", PrinterName = "record-only", SplitAllowed = false, ChunkPauseMs = 0 };
            var sides1 = new[]
            {
                new PrintSide { PageNumber = 1, SheetIndex = 0, Pass = 1, Label = "probe" },
                new PrintSide { PageNumber = 3, SheetIndex = 1, Pass = 1, Label = "probe" },
            };
            var sides2 = new[]
            {
                new PrintSide { PageNumber = null, SheetIndex = 1, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "probe" },
                new PrintSide { PageNumber = 2, SheetIndex = 0, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "probe" },
            };
            var plan = new ManualDuplexJobPlan(
                new ManualDuplexPassJob(job1, sides1),
                new ManualDuplexPassJob(job2, sides2),
                EstimateSeconds: 0,
                GateRatio: null,
                GateExtra: 0,
                Sheets: 2,
                FlipTimeoutSeconds: 600);
            using var backend = new RecordOnlyBackend();
            using var worker = PrintWorker.ForManualDuplex(backend, new ManualDuplexSession(() => 0), plan);
            var pass1 = worker.Run();
            var gated = false;
            try
            {
                worker.RunPass2();
            }
            catch (InvalidOperationException)
            {
                gated = true;
            }

            if (!gated || backend.PagesRecorded != 2 || worker.Snapshot.Phase != PrintWorkerPhase.AwaitingOperator)
            {
                writer.WriteLine("PRINTWORKER FAILED gate/phase mismatch");
                return 1;
            }

            if (!worker.Continue())
            {
                writer.WriteLine("PRINTWORKER FAILED continue gate not open with zero estimate");
                return 1;
            }

            var pass2 = worker.RunPass2();
            var snapshot = worker.Snapshot;
            if (snapshot.Phase != PrintWorkerPhase.Completed || backend.PagesRecorded != 4 || pass1.PagesSent != 2 || pass2.PagesSent != 2)
            {
                writer.WriteLine("PRINTWORKER FAILED completion mismatch");
                return 1;
            }

            writer.WriteLine(
                $"PRINTWORKER OK phase={snapshot.Phase} pass1Sides={pass1.PagesSent} pass2Sides={pass2.PagesSent} "
                + $"pagesRecorded={backend.PagesRecorded} gatedBeforeContinue={gated} printAttempted=False");
            return 0;
        }
        catch (Exception exception)
        {
            writer.WriteLine("PRINTWORKER FAILED error=" + exception.Message);
            return 1;
        }
    }
}
