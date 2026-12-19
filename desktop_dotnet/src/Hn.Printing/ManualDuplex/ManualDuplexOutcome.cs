namespace Hn.Printing.ManualDuplex;

public enum ManualDuplexOutcomeKind
{
    Completed,
    Skipped,
    Pass1Failed,
    Pass2Failed,
}

/// <summary>一次手动双面两趟执行的结果事件（完成/跳过/第 1 趟失败/第 2 趟失败，带第 1/2 趟结果与原异常）。</summary>
public sealed record ManualDuplexOutcomeEvent(
    ManualDuplexOutcomeKind Kind,
    ManualDuplexJobPlan Plan,
    PrintJobRunResult? Pass1Result,
    PrintJobRunResult? Pass2Result,
    Exception? Exception)
{
    /// <summary>
    /// 第 1 趟是否已经出过纸（硬规矩 13）：0 页未出纸失败只是普通失败，NOT 半成品，不入补救台账；
    /// 已发过面（PagesEmitted&gt;0）后的失败才需要补救。
    /// </summary>
    public bool Pass1ProducedPaper =>
        Pass1Result is { PagesSent: > 0 }
        || Exception is PrintBackendException { PagesEmitted: > 0 };
}

/// <summary>控制器结果观察者（P1-02e 补救台账/作业状态适配点）：实现方不得抛异常影响打印主流程。</summary>
public interface IManualDuplexOutcomeSink
{
    void OnOutcome(ManualDuplexOutcomeEvent outcome);
}
