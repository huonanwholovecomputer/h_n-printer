using System.Text.Json;
using System.Text.Json.Serialization;
using Hn.Core.Duplex;

namespace Hn.Persistence;

/// <summary>
/// 台账里一个文件的打印计划（与 Python <c>duplex_remedy</c> 的 file_plans 项同形）。
/// 未知字段保存在 <see cref="ExtensionData"/>，读旧 JSON 再写回不丢键。
/// </summary>
public sealed class DuplexRemedyFilePlan
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = "文件";

    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;

    /// <summary>null = 跟档案默认（second_rotate_180）走；不要把 null 折成 false。</summary>
    [JsonPropertyName("second_rotate")]
    public bool? SecondRotate { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();
}

/// <summary>
/// 台账记录里的任务快照项。字段与 Python <c>duplex_remedy._normalize_item</c> 对齐；
/// 未知字段保存在 <see cref="ExtensionData"/>。
/// </summary>
public sealed class DuplexRemedyItem
{
    [JsonPropertyName("idx")]
    public int Idx { get; set; } = -1;

    [JsonPropertyName("tab_key")]
    public string TabKey { get; set; } = string.Empty;

    [JsonPropertyName("task_id")]
    public int TaskId { get; set; }

    [JsonPropertyName("order_id")]
    public int OrderId { get; set; }

    [JsonPropertyName("order_number")]
    public string OrderNumber { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("file_path")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("copies")]
    public int Copies { get; set; } = 1;

    [JsonPropertyName("duplex")]
    public string Duplex { get; set; } = "off";

    [JsonPropertyName("page_range")]
    public string PageRange { get; set; } = string.Empty;

    [JsonPropertyName("page_count")]
    public int PageCount { get; set; }

    [JsonPropertyName("owner_name")]
    public string OwnerName { get; set; } = string.Empty;

    [JsonPropertyName("is_admin_print")]
    public bool IsAdminPrint { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();
}

/// <summary>
/// 手动双面半成品补救台账记录（对应 Python <c>duplex_remedy.py</c> 的 record dict）。
/// 所有配置/未知字段用 <see cref="ExtensionData"/> 原样保留。
/// </summary>
public sealed class DuplexRemedyRecord
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = "pending";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "pass1_done";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("printer")]
    public string Printer { get; set; } = string.Empty;

    [JsonPropertyName("paper")]
    public string Paper { get; set; } = string.Empty;

    [JsonPropertyName("dpi")]
    public int Dpi { get; set; }

    [JsonPropertyName("scale_mode")]
    public string ScaleMode { get; set; } = "fit";

    [JsonPropertyName("scale_percent")]
    public int ScalePercent { get; set; } = 100;

    [JsonPropertyName("rotate_mode")]
    public string RotateMode { get; set; } = "per_file";

    [JsonPropertyName("rotate")]
    public bool Rotate { get; set; }

    [JsonPropertyName("first")]
    public string First { get; set; } = "odd";

    [JsonPropertyName("reverse_second")]
    public bool ReverseSecond { get; set; } = true;

    [JsonPropertyName("second_rotate_180")]
    public bool SecondRotate180 { get; set; } = true;

    [JsonPropertyName("landscape_fill")]
    public bool LandscapeFill { get; set; } = true;

    [JsonPropertyName("tray_foreign")]
    public int TrayForeign { get; set; }

    [JsonPropertyName("sheet_count")]
    public int SheetCount { get; set; }

    [JsonPropertyName("total_sides")]
    public int TotalSides { get; set; }

    [JsonPropertyName("file_plans")]
    public List<DuplexRemedyFilePlan> FilePlans { get; set; } = new();

    [JsonPropertyName("items")]
    public List<DuplexRemedyItem> Items { get; set; } = new();

    [JsonPropertyName("pdf")]
    public string Pdf { get; set; } = string.Empty;

    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }

    [JsonPropertyName("last_error")]
    public string LastError { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new();
}

/// <summary>读清单结果：Records 已归一（含已完成/已作废；调用方按需筛 pending）。</summary>
public sealed record DuplexRemedyReadResult(
    IReadOnlyList<DuplexRemedyRecord> Records,
    bool Healthy,
    IReadOnlyDictionary<string, JsonElement> TopLevelExtra);

/// <summary>
/// <see cref="DuplexRemedyLedger.BuildPlan"/> 的结果：失败不抛异常，用 <see cref="Success"/>/<see cref="Error"/> 表达。
/// <see cref="CanReprintSecondPassOnly"/> 对应 Python 界面口径：只有 stage=pass1_done 才允许只补打第 2 趟；
/// stage=pass2_partial 的纸叠已不能再用，只能整单重打或作废。
/// </summary>
public sealed record DuplexRemedyPlanResult(
    bool Success,
    PrintPlan? Plan,
    string? Error,
    string Stage,
    bool CanReprintSecondPassOnly);
