namespace Hn.Agent.Client;

/// <summary>agent API 的连接状态文件（%APPDATA%\HN打印工具\agent_api.json）。</summary>
public sealed class AgentState
{
    public bool Enabled { get; set; }

    public int Schema { get; set; }

    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; }

    public string Token { get; set; } = string.Empty;

    public int Pid { get; set; }

    public string AppVersion { get; set; } = string.Empty;

    public string App { get; set; } = string.Empty;

    public long StartedAt { get; set; }

    public string UpdatedAt { get; set; } = string.Empty;

    public bool IsUsable => Enabled && Port > 0 && Token.Length >= 32;
}

/// <summary><c>status</c> 的 result（字段名与 agent_ops.op_status 一致）。</summary>
public sealed class AgentStatus
{
    public string App { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public int Pid { get; set; }

    public int TabCount { get; set; }

    public string CurrentTab { get; set; } = string.Empty;

    public string PrintingTab { get; set; } = string.Empty;

    public bool Busy { get; set; }

    public bool StackMode { get; set; }

    public string PrinterName { get; set; } = string.Empty;

    public int Members { get; set; }

    public bool CloudEnabled { get; set; }

    public bool CloudConnected { get; set; }

    public int PendingCalls { get; set; }

    public List<string> Notes { get; set; } = new();
}

/// <summary><c>tabs_list</c> / <c>tabs_get</c> 里的一个标签页摘要。</summary>
public class AgentTabBrief
{
    public string Tab { get; set; } = string.Empty;

    public int Files { get; set; }

    public int Pages { get; set; }

    public double Cost { get; set; }

    public bool PagesUnknown { get; set; }

    public bool Frozen { get; set; }

    public bool Printing { get; set; }

    public string OwnerName { get; set; } = string.Empty;

    public bool IsAdminPrint { get; set; }

    public bool DeliveryEnabled { get; set; }

    public string DeliveryLocation { get; set; } = string.Empty;

    public string Urgency { get; set; } = string.Empty;

    public bool CoverPage { get; set; }

    public string Remark { get; set; } = string.Empty;
}

/// <summary><c>tabs_list</c> 的 result。</summary>
public sealed class AgentTabList
{
    public string CurrentTab { get; set; } = string.Empty;

    public List<AgentTabBrief> Tabs { get; set; } = new();
}

/// <summary><c>tabs_get</c> 里的一个文件（只取界面要用的字段）。</summary>
public sealed class AgentJob
{
    public int Index { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public int Copies { get; set; }

    public string Duplex { get; set; } = string.Empty;

    public string DuplexMode { get; set; } = string.Empty;

    public string PageRange { get; set; } = string.Empty;

    public int PageCount { get; set; }

    public int PagesSelected { get; set; }

    public bool SimplexEnabled { get; set; }

    public string SimplexPages { get; set; } = string.Empty;

    public string Remark { get; set; } = string.Empty;

    public string Engine { get; set; } = string.Empty;

    public int Dpi { get; set; }

    public string ImageOrientation { get; set; } = string.Empty;

    public double Cost { get; set; }

    public int? OrderId { get; set; }
}

/// <summary><c>tabs_get</c> 的 result（摘要 + 文件列表）。</summary>
public sealed class AgentTabDetail : AgentTabBrief
{
    public List<AgentJob> Jobs { get; set; } = new();
}

/// <summary><c>tabs_print</c> 的 result。</summary>
public sealed class AgentPrintResult
{
    public bool Started { get; set; }

    public string Tab { get; set; } = string.Empty;

    public int Files { get; set; }
}

/// <summary><c>files_add</c> 的 result。</summary>
public sealed class AgentFilesAddResult
{
    public string Tab { get; set; } = string.Empty;

    public int Added { get; set; }

    public int Requested { get; set; }

    public List<AgentJob> Jobs { get; set; } = new();
}

/// <summary><c>files_remove</c> 的 result。</summary>
public sealed class AgentFilesRemoveResult
{
    public string Tab { get; set; } = string.Empty;

    public string Removed { get; set; } = string.Empty;

    public int Files { get; set; }
}

/// <summary><c>files_reorder</c> 后的顺序快照项。</summary>
public sealed class AgentOrderEntry
{
    public int Index { get; set; }

    public string Name { get; set; } = string.Empty;

    public string BundleId { get; set; } = string.Empty;
}

/// <summary><c>files_reorder</c> 的 result。</summary>
public sealed class AgentReorderResult
{
    public string Tab { get; set; } = string.Empty;

    public bool Changed { get; set; }

    public int Moved { get; set; }

    public int Start { get; set; }

    public List<AgentOrderEntry> Files { get; set; } = new();
}
