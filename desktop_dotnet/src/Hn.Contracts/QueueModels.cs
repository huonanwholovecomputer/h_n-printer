using System.Text.Json.Serialization;

namespace Hn.Engine.Client;

/// <summary><c>queue.inspect</c> 的入参。省略 ConfigPath ⇒ 引擎用 %APPDATA% 下的正式配置。</summary>
public sealed class QueueInspectRequest
{
    [JsonPropertyName("configPath")]
    public string? ConfigPath { get; set; }
}

/// <summary>队列里的一批任务（一个标签页/订单的打印批次）。</summary>
public sealed class QueueItemInfo
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("tab")]
    public string Tab { get; set; } = string.Empty;

    [JsonPropertyName("created")]
    public double Created { get; set; }

    /// <summary>true = 重启后从磁盘捡回，必须等操作员点「▶ 继续队列」（绝不自动出纸）。</summary>
    [JsonPropertyName("resume")]
    public bool Resume { get; set; }

    [JsonPropertyName("jobCount")]
    public int JobCount { get; set; }

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    [JsonPropertyName("jobs")]
    public List<QueueJobInfo> Jobs { get; set; } = new();
}

/// <summary>队列项里的一个文件（只保留显示字段）。</summary>
public sealed class QueueJobInfo
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    [JsonPropertyName("pageRange")]
    public string PageRange { get; set; } = string.Empty;

    [JsonPropertyName("copies")]
    public int Copies { get; set; }

    [JsonPropertyName("duplex")]
    public string Duplex { get; set; } = "on";
}

/// <summary>
/// <c>queue.inspect</c> 的 result：`print_config.json` 里 `print_queue` 的只读快照。
/// 只读展示，没有任何「开始打 / 继续队列」动作。
/// </summary>
public sealed class QueueInspectResult
{
    [JsonPropertyName("configPath")]
    public string ConfigPath { get; set; } = string.Empty;

    [JsonPropertyName("exists")]
    public bool Exists { get; set; }

    [JsonPropertyName("readable")]
    public bool Readable { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("hasQueue")]
    public bool HasQueue { get; set; }

    [JsonPropertyName("stackMode")]
    public bool StackMode { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("items")]
    public List<QueueItemInfo> Items { get; set; } = new();
}
