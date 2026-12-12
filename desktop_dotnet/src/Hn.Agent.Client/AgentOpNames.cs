namespace Hn.Agent.Client;

/// <summary>
/// 本操作端消费的 agent API op 名。**唯一列在这里**，不许在调用点写字符串字面量。
///
/// 为什么值得单独一个类：真程序（<c>local_print_tool/agent_ops.py</c> 的 <c>_OPS</c>）
/// 用的是**带点**的名字（<c>tabs.list</c> / <c>files.add</c> …），不是下划线。
/// 2026-12-12 第一次真连时就是这里写错（假 HTTP 测试跟着错名一起写死，全绿），
/// 真程序回 <c>unknown_op</c>。现在由
/// <c>other/tests/fixtures/agent/agent_ops.json</c>（从 Python 源码生成的真实 op 表）
/// 在 xUnit 里逐个核对，漂移必红。
/// </summary>
public static class AgentOpNames
{
    public const string Status = "status";

    public const string TabsList = "tabs.list";

    public const string TabsGet = "tabs.get";

    public const string TabsCreate = "tabs.create";

    public const string TabsUpdate = "tabs.update";

    public const string TabsPrint = "tabs.print";

    public const string FilesAdd = "files.add";

    public const string FilesUpdate = "files.update";

    public const string FilesRemove = "files.remove";

    public const string FilesReorder = "files.reorder";

    /// <summary>本客户端实际发出的全部 op（供契约夹具测试逐条核对）。</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        Status,
        TabsList,
        TabsGet,
        TabsCreate,
        TabsUpdate,
        TabsPrint,
        FilesAdd,
        FilesUpdate,
        FilesRemove,
        FilesReorder,
    };
}
