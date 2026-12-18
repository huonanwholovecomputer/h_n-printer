using System.Text.Json.Serialization;

namespace Hn.Engine.Client;

/// <summary><c>stack.inspect</c> 的入参。省略 StoreRoot ⇒ 引擎用 %APPDATA% 下的正式目录。</summary>
public sealed class StackInspectRequest
{
    /// <summary>批次根目录（绝对路径）；null = 引擎默认（不创建目录）。</summary>
    [JsonPropertyName("storeRoot")]
    public string? StoreRoot { get; set; }
}

/// <summary>攒批里的一份文件计划（只读视图；页序口径来自 Python 账本）。</summary>
public sealed class StackFilePlanInfo
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; }

    [JsonPropertyName("secondRotate")]
    public bool? SecondRotate { get; set; }

    /// <summary>该份纸已被操作员取走（第 2 趟不再送）。</summary>
    [JsonPropertyName("taken")]
    public bool Taken { get; set; }

    /// <summary>该份第 2 趟全为空白占位（可整份取走）。</summary>
    [JsonPropertyName("secondBlank")]
    public bool SecondBlank { get; set; }

    /// <summary>第 2 趟槽位序列；null = 空白占位。</summary>
    [JsonPropertyName("secondPages")]
    public List<int?> SecondPages { get; set; } = new();
}

/// <summary>纸叠里的一单。</summary>
public sealed class StackEntryInfo
{
    [JsonPropertyName("seq")]
    public int Seq { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("orderNumber")]
    public string OrderNumber { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    [JsonPropertyName("sheetCount")]
    public int SheetCount { get; set; }

    [JsonPropertyName("presentSheets")]
    public int PresentSheets { get; set; }

    [JsonPropertyName("originalSheets")]
    public int OriginalSheets { get; set; }

    [JsonPropertyName("takenPlans")]
    public List<int> TakenPlans { get; set; } = new();

    [JsonPropertyName("rotate")]
    public bool Rotate { get; set; }

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("filePlans")]
    public List<StackFilePlanInfo> FilePlans { get; set; } = new();
}

/// <summary>
/// <c>stack.inspect</c> 的 result：攒批模式当前还欠第 2 趟的那一叠纸。
/// 全部字段只读；C# 不重算页序/张数，只显示 Python 账本的结论。
/// </summary>
public sealed class StackInspectResult
{
    [JsonPropertyName("storeRoot")]
    public string StoreRoot { get; set; } = string.Empty;

    [JsonPropertyName("hasBatch")]
    public bool HasBatch { get; set; }

    [JsonPropertyName("batchId")]
    public string BatchId { get; set; } = string.Empty;

    [JsonPropertyName("capacity")]
    public int Capacity { get; set; }

    [JsonPropertyName("warnAfterSec")]
    public int WarnAfterSec { get; set; }

    [JsonPropertyName("first")]
    public string First { get; set; } = string.Empty;

    [JsonPropertyName("rotate")]
    public bool? Rotate { get; set; }

    [JsonPropertyName("tainted")]
    public bool Tainted { get; set; }

    [JsonPropertyName("taintReason")]
    public string TaintReason { get; set; } = string.Empty;

    [JsonPropertyName("pass2Inflight")]
    public bool Pass2Inflight { get; set; }

    [JsonPropertyName("entryCount")]
    public int EntryCount { get; set; }

    [JsonPropertyName("totalSheets")]
    public int TotalSheets { get; set; }

    [JsonPropertyName("presentSheetCount")]
    public int PresentSheetCount { get; set; }

    [JsonPropertyName("originalSheetCount")]
    public int OriginalSheetCount { get; set; }

    [JsonPropertyName("takenSheetCount")]
    public int TakenSheetCount { get; set; }

    [JsonPropertyName("remaining")]
    public int Remaining { get; set; }

    [JsonPropertyName("entries")]
    public List<StackEntryInfo> Entries { get; set; } = new();
}
