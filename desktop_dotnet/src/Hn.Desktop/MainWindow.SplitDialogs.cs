using System.IO;
using System.Windows;
using Hn.Core.Batching;
using Hn.Desktop.Interaction;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop;

/// <summary>
/// 主窗口 · 拆单打印常驻窗接线（2026-12-31 同步 Python SplitPrintDialog）：
///   · 空白页拆单：询问 / 打印单面组 / 取纸确认 / 打印双面组 全部驱动同一个 SplitPrintDialog 对象；
///   · 大作业分块：打印第 k/N 块 / 第 k 块出完等确认 也走同一个窗口（按阶段切模式）；
///   · 无人值守（interactive=false）不弹窗：blank_split_interactive 跟随 interactive，
///     大作业分块保持「块间自动继续」，绝不卡在没人点的按钮上；
///   · 空白页拆单流程进行中，其内部子批次不另开大作业分块窗（同一个窗口只展示拆单阶段）。
/// </summary>
public partial class MainWindow
{
    private SplitPrintDialog? _splitDialog;
    private TaskCompletionSource<BlankSplitDecision>? _pendingSplitDecision;
    private TaskCompletionSource<bool>? _pendingPickupDecision;
    private TaskCompletionSource<bool>? _pendingChunkGate;
    private volatile bool _splitFlowActive;

    /// <summary>测试可替换大作业分块确认（参数 = 块边界信息；返回 false 停止后续分块）。</summary>
    internal Func<PrintChunkGateInfo, bool>? BigJobChunkGateHandler { get; set; }

    internal SplitPrintDialog? SplitDialogForTest => _splitDialog;

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.Invoke(action);
    }

    private SplitPrintDialog EnsureSplitDialog()
    {
        if (_splitDialog is not null)
        {
            return _splitDialog;
        }

        var dialog = new SplitPrintDialog();
        dialog.SplitChoice += OnSplitDialogChoice;
        dialog.PickupChoice += OnSplitDialogPickupChoice;
        dialog.ChunkContinue += OnSplitDialogChunkContinue;
        _splitDialog = dialog;
        return dialog;
    }

    private void ShowSplitDialog(SplitPrintDialog dialog)
    {
        if (!IsVisible || IsHeadlessInvocation())
        {
            return;
        }

        if (!dialog.IsVisible && double.IsNaN(dialog.Left))
        {
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            var targetLeft = Left + Math.Max(20, (ActualWidth - dialog.Width) / 2);
            var targetTop = Top + 110;
            if (Left > -10000 && Top > -10000)
            {
                // 留在当前显示器工作区内，避免主窗贴边/最大化时弹窗跑到屏幕外。
                var work = SystemParameters.WorkArea;
                targetLeft = Math.Max(work.Left + 16, Math.Min(work.Right - dialog.Width - 16, targetLeft));
                targetTop = Math.Max(work.Top + 16, Math.Min(work.Bottom - 200, targetTop));
            }

            dialog.Left = targetLeft;
            dialog.Top = targetTop;
        }

        if (!dialog.IsVisible)
        {
            dialog.Show();
        }
        else
        {
            dialog.Activate();
        }
    }

    private void FinishSplitDialog()
    {
        _pendingSplitDecision?.TrySetResult(new BlankSplitDecision("whole", false));
        _pendingSplitDecision = null;
        _pendingPickupDecision?.TrySetResult(false);
        _pendingPickupDecision = null;
        _pendingChunkGate?.TrySetResult(false);
        _pendingChunkGate = null;
        _splitDialog?.Finish();
    }

    private void HideSplitDialogForHandoff()
    {
        if (_splitDialog is { } dialog)
        {
            dialog.Finish();
        }
    }

    /// <summary>coordinator 的统一确认入口（询问拆单 / 单面组取纸）。测试可仍用 BlankSplitPromptHandler 覆盖。</summary>
    private async Task<BlankSplitDecision> DecideBlankSplitAsync(BlankSplitPrompt prompt)
    {
        if (BlankSplitPromptHandler is not null)
        {
            var ok = await BlankSplitPromptHandler(prompt).ConfigureAwait(false);
            return new BlankSplitDecision(ok ? "split" : "whole", false);
        }

        if (!IsVisible || IsHeadlessInvocation())
        {
            return new BlankSplitDecision("whole", false);
        }

        if (prompt.Kind == "pickup")
        {
            var pickupTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUi(() =>
            {
                if (!IsVisible || IsHeadlessInvocation())
                {
                    pickupTcs.TrySetResult(false);
                    return;
                }

                var dialog = EnsureSplitDialog();
                _pendingPickupDecision = pickupTcs;
                var files = prompt.SimplexPrintFiles > 0 ? prompt.SimplexPrintFiles : prompt.Stat.SimplexLabels.Count;
                dialog.ShowBlankPickup(new SplitBlankPickupPayload(files, prompt.TakeSheets, prompt.ManualDuplex));
                ShowSplitDialog(dialog);
            });
            var taken = await pickupTcs.Task.ConfigureAwait(false);
            if (ReferenceEquals(_pendingPickupDecision, pickupTcs)) _pendingPickupDecision = null;
            return new BlankSplitDecision(taken ? "split" : "whole", false);
        }

        var decisionTcs = new TaskCompletionSource<BlankSplitDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUi(() =>
        {
            if (!IsVisible || IsHeadlessInvocation())
            {
                decisionTcs.TrySetResult(new BlankSplitDecision("whole", false));
                return;
            }

            var dialog = EnsureSplitDialog();
            _pendingSplitDecision = decisionTcs;
            dialog.ShowBlankAsk(new SplitBlankAskPayload(
                BlankSplit.Describe(prompt.Stat, prompt.Threshold, prompt.MinBlanks),
                prompt.Stat.Percent,
                prompt.Stat.Sheets,
                prompt.Stat.Blanks,
                prompt.Stat.SimplexLabels.Count,
                prompt.Stat.DuplexLabels.Count,
                prompt.ManualDuplex,
                prompt.Threshold,
                prompt.MinBlanks));
            ShowSplitDialog(dialog);
        });
        var decision = await decisionTcs.Task.ConfigureAwait(false);
        if (ReferenceEquals(_pendingSplitDecision, decisionTcs)) _pendingSplitDecision = null;
        return decision;
    }

    private void OnSplitDialogChoice(string choice, bool remember)
    {
        if (choice == "split" && remember)
        {
            RememberBlankSplitNoAsk();
        }

        var tcs = _pendingSplitDecision;
        _pendingSplitDecision = null;
        tcs?.TrySetResult(new BlankSplitDecision(choice, remember));
    }

    private void OnSplitDialogPickupChoice(bool taken)
    {
        var tcs = _pendingPickupDecision;
        _pendingPickupDecision = null;
        tcs?.TrySetResult(taken);
    }

    private void OnSplitDialogChunkContinue(bool go)
    {
        var tcs = _pendingChunkGate;
        _pendingChunkGate = null;
        tcs?.TrySetResult(go);
    }

    private void RememberBlankSplitNoAsk()
    {
        try
        {
            var path = Path.Combine(SprintDataDirectory, "print_config.json");
            PrintConfigStore.Update(path, document => document.BlankSplitAsk = false);
            PushLog("✓ 已记住：以后达到拆单条件直接拆成两次，不再询问");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            PushLog("保存「空白拆单不再询问」失败：" + exception.Message);
        }
    }

    private void HandleBlankSplitStage(BlankSplitStageUpdate update)
    {
        if (update.Stage == "printing_simplex" || update.Stage == "printing_rest")
        {
            _splitFlowActive = true;
            if (BlankSplitPromptHandler is null && IsVisible && !IsHeadlessInvocation())
            {
                var dialog = EnsureSplitDialog();
                dialog.ShowBlankPrinting(
                    update.Stage == "printing_rest" ? "rest" : "simplex",
                    new SplitBlankPrintingPayload(update.Files, update.Sheets));
                ShowSplitDialog(dialog);
            }

            return;
        }

        if (update.Stage is "aborted" or "done")
        {
            _splitFlowActive = false;
            if (BlankSplitPromptHandler is null)
            {
                FinishSplitDialog();
            }
            else
            {
                _splitDialog?.Finish();
            }
        }
    }

    private void ShowBigJobPrintingStage(PrintChunkStartInfo info)
    {
        if (!IsVisible || IsHeadlessInvocation())
        {
            return;
        }

        RunOnUi(() =>
        {
            if (!IsVisible || IsHeadlessInvocation())
            {
                return;
            }

            var dialog = EnsureSplitDialog();
            dialog.ShowBigJobPrinting(new SplitBigJobPrintingPayload(info.Index, info.Total, info.Sides, info.AllSides));
            ShowSplitDialog(dialog);
        });
    }

    /// <summary>
    /// 大作业分块第 k 块出完：把确认请求送到常驻窗并阻塞 worker 线程等操作员点击。
    /// 取消 / 关闭 ⇒ 返回 false（停止后续分块）；窗口更新异常 fail-open 返回 true（不卡死打印）。
    /// </summary>
    private bool WaitForBigJobChunkConfirmation(PrintChunkGateInfo info, CancellationToken cancellationToken)
    {
        if (!IsVisible || IsHeadlessInvocation())
        {
            return true;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RunOnUi(() =>
            {
                if (!IsVisible || IsHeadlessInvocation())
                {
                    tcs.TrySetResult(true);
                    return;
                }

                var dialog = EnsureSplitDialog();
                _pendingChunkGate = tcs;
                dialog.ShowBigJobWait(new SplitBigJobWaitPayload(
                    info.IndexDone, info.Total, info.NextIndex, info.SidesDone, info.NextSides, info.AllSides, info.Drained));
                ShowSplitDialog(dialog);
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or TaskCanceledException)
        {
            return true;
        }

        while (!tcs.Task.Wait(200))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    RunOnUi(() =>
                    {
                        if (ReferenceEquals(_pendingChunkGate, tcs))
                        {
                            _pendingChunkGate = null;
                            _splitDialog?.Finish();
                        }
                    });
                }
                catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
                {
                }

                return false;
            }
        }

        return tcs.Task.Result;
    }
}
