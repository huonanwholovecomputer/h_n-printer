using System.Text.Json.Nodes;

namespace Hn.Agent;

/// <summary>主窗口文件列表与 Agent 工作区之间双向同步的快照（仅数据，不依赖 WPF）。</summary>
public sealed class AgentHostJob
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public int Copies { get; set; } = 1;
    public string Duplex { get; set; } = "off";
    public string DuplexMode { get; set; } = "";
    public string PageRange { get; set; } = "";
    public int PageCount { get; set; }
    public bool PagesKnown { get; set; }
    public IReadOnlyList<int> LandscapePages { get; set; } = Array.Empty<int>();
    public string? InspectErrorCode { get; set; }
    public string? InspectErrorMessage { get; set; }
    public bool SimplexEnabled { get; set; }
    public string SimplexPages { get; set; } = "";
    public string Remark { get; set; } = "";
    public string Engine { get; set; } = "";
    public int Dpi { get; set; }
    public string ImageOrientation { get; set; } = "auto";
    public string MdEngine { get; set; } = "";
    public JsonObject XlsxOptions { get; set; } = new();
    public JsonObject PptOptions { get; set; } = new();
    public string ColorMode { get; set; } = "grayscale";
    public bool Collate { get; set; } = true;
    public int PagesPerSheet { get; set; } = 1;
}

public sealed class AgentHostStatus
{
    public bool Busy { get; set; }
    public string PrintingTab { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public int MemberCount { get; set; } = 1;
    public bool CloudEnabled { get; set; }
    public bool CloudConnected { get; set; }
    public bool StackMode { get; set; }
    public string? Note { get; set; }
}

public sealed record AgentPageInfo(int? Pages, IReadOnlyList<int> LandscapePages, string? ErrorCode = null, string? ErrorMessage = null);
