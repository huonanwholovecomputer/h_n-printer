using Xunit;

// WPF Application 每个 AppDomain 只能创建一个：串行执行，AgentLifecycle/SprintFlow 共用 Application.Current。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
