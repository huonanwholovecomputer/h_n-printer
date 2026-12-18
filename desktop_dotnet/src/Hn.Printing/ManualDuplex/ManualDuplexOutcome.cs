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
    Exception? Exception);

/// <summary>控制器结果观察者（P1-02e 补救台账/作业状态适配点）：实现方不得抛异常影响打印主流程。</summary>
public interface IManualDuplexOutcomeSink
{
    void OnOutcome(ManualDuplexOutcomeEvent outcome);
}
