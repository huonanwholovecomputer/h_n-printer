using Hn.Persistence;

namespace Hn.Printing.ManualDuplex;

/// <summary>
/// 手动双面控制器 → 半成品补救台账的适配器（P1-02e，硬规矩 13）：
///   · 跳过 / 第 1 趟失败（已出过纸）/ 第 2 趟失败 → 调记录工厂构造 <see cref="DuplexRemedyRecord"/>，追加到 <see cref="DuplexRemedyLedger"/>，
///     并触发 jobStalled(id, reason) 回调（不是 job_finished(false)，失败计数不加）；
///   · 第 2 趟失败且异常为部分出纸（<see cref="PrintBackendException.PartialOutput"/>）→ stage=pass2_partial；
///     其余补救 → stage=pass1_done；last_error 记录异常可读消息；
///   · 两趟都成功（Completed）→ 不写台账、不触发 job_stalled；
///   · 记录工厂收到完整事件（含两趟计划/结果/原始异常/部分出纸判定），负责填 printer/items/file_plans/pdf 等；
///     返回 null 表示调用方决定无需补救；
///   · 控制器捕获观察者异常，确保台账写入失败不吞/不覆盖原始打印异常。
/// </summary>
public sealed class DuplexRemedyOutcomeSink : IManualDuplexOutcomeSink
{
    private readonly DuplexRemedyLedger _ledger;
    private readonly Func<ManualDuplexOutcomeEvent, DuplexRemedyRecord?> _recordFactory;
    private readonly Action<string, string>? _jobStalled;
    private readonly Action<string>? _log;

    public DuplexRemedyOutcomeSink(
        DuplexRemedyLedger ledger,
        Func<ManualDuplexOutcomeEvent, DuplexRemedyRecord?> recordFactory,
        Action<string, string>? jobStalled = null,
        Action<string>? log = null)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _recordFactory = recordFactory ?? throw new ArgumentNullException(nameof(recordFactory));
        _jobStalled = jobStalled;
        _log = log;
    }

    public DuplexRemedyRecord? LastRecord { get; private set; }
    public string? LastRecordId => LastRecord?.Id;
    public ManualDuplexOutcomeKind? LastOutcome { get; private set; }
    public int CompletedCount { get; private set; }
    public int StalledCount { get; private set; }
    public int SaveFailureCount { get; private set; }
    public bool LastSaveFailed { get; private set; }
    public string LastError { get; private set; } = string.Empty;

    public void OnOutcome(ManualDuplexOutcomeEvent outcome)
    {
        if (outcome is null)
        {
            return;
        }

        LastOutcome = outcome.Kind;
        LastError = string.Empty;
        LastSaveFailed = false;
        if (outcome.Kind == ManualDuplexOutcomeKind.Completed)
        {
            CompletedCount++;
            return;
        }

        // 硬规矩 13：第 1 趟 0 页未出纸失败不算半成品（纸没进机器/没有未配对的半成品），
        // 不得记入补救台账、不得发 job_stalled；只有已经出过纸的失败才需要补救。
        if (outcome.Kind == ManualDuplexOutcomeKind.Pass1Failed && !outcome.Pass1ProducedPaper)
        {
            return;
        }

        var record = _recordFactory(outcome);
        if (record is null)
        {
            return;
        }

        record.State = DuplexRemedyLedger.StatePending;
        if (outcome.Kind == ManualDuplexOutcomeKind.Pass2Failed)
        {
            var partial = outcome.Exception is PrintBackendException { PartialOutput: true };
            record.Stage = partial ? DuplexRemedyLedger.StagePass2Partial : DuplexRemedyLedger.StagePass1Done;
            if (outcome.Exception is not null)
            {
                record.LastError = outcome.Exception.Message;
            }
        }
        else if (outcome.Kind == ManualDuplexOutcomeKind.Pass1Failed)
        {
            // 硬规矩 13 安全修正：第 1 趟中途失败且已出部分纸，纸叠不完整，绝不可开放「仅补打第 2 趟」，
            // 必须标为 pass2_partial（只能整单重打或作废）。
            record.Stage = DuplexRemedyLedger.StagePass2Partial;
            if (outcome.Exception is not null)
            {
                record.LastError = outcome.Exception.Message;
            }
        }
        else
        {
            record.Stage = DuplexRemedyLedger.StagePass1Done;
        }

        var saved = _ledger.Add(record);
        if (saved is null)
        {
            // L2-4 / Save false：台账没落盘就绝不能假装已有可补打记录（不返回 id、不标记完成）；
            // 明确中文报错并仍发失败/困住信号，让调用方与操作员知道要人工核对，可重试。
            LastRecord = null;
            LastSaveFailed = true;
            SaveFailureCount++;
            StalledCount++;
            LastError = "半成品补救台账记录失败：写入失败（记录未落盘，不得报成功或清空任务；"
                + "请检查磁盘空间/权限并人工核对出纸槽后重试）：" + record.Reason;
            _log?.Invoke(LastError);
            _jobStalled?.Invoke(string.Empty, LastError);
            return;
        }

        LastSaveFailed = false;
        LastRecord = saved;
        StalledCount++;
        _jobStalled?.Invoke(saved.Id, saved.Reason);
    }
}
