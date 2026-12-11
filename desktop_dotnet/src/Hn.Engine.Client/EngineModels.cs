using System.Text.Json.Serialization;

namespace Hn.Engine.Client;

// ============================================================
// 请求模型（camelCase，与 engine-api.v1.md 的 args 字段一一对应）
// ============================================================

/// <summary>批内一份文件的打印计划（pages 为**已应用页码范围**后的 1-based 页码）。</summary>
public sealed class PlanFileSpec
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;

    /// <summary>该文件第 2 面是否转 180°；null = 跟 <see cref="PlanDuplexRequest.SecondRotate180"/> 走。</summary>
    [JsonPropertyName("secondRotate")]
    public bool? SecondRotate { get; set; }
}

/// <summary>封面拆单入口：一份文件里部分页单面、其余双面。</summary>
public sealed class FromPagesSpec
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;

    [JsonPropertyName("simplexPages")]
    public List<int> SimplexPages { get; set; } = new();

    [JsonPropertyName("secondRotate")]
    public bool? SecondRotate { get; set; }
}

/// <summary><c>plan.duplex</c> 的 args；<see cref="Files"/> 与 <see cref="FromPages"/> 二选一。</summary>
public sealed class PlanDuplexRequest
{
    [JsonPropertyName("files")]
    public List<PlanFileSpec>? Files { get; set; }

    [JsonPropertyName("fromPages")]
    public FromPagesSpec? FromPages { get; set; }

    [JsonPropertyName("copies")]
    public int Copies { get; set; } = 1;

    [JsonPropertyName("first")]
    public string First { get; set; } = "odd";

    [JsonPropertyName("reverseSecond")]
    public bool ReverseSecond { get; set; } = true;

    [JsonPropertyName("secondRotate180")]
    public bool SecondRotate180 { get; set; } = true;
}

/// <summary><c>sheets.count</c> 的 args。</summary>
public sealed class SheetsCountRequest
{
    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("simplexPages")]
    public List<int> SimplexPages { get; set; } = new();
}

/// <summary><c>price.calc</c> 的 args。</summary>
public sealed class PriceRequest
{
    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    [JsonPropertyName("copies")]
    public int Copies { get; set; } = 1;

    [JsonPropertyName("duplex")]
    public string Duplex { get; set; } = "on";

    [JsonPropertyName("simplexPrice")]
    public double SimplexPrice { get; set; } = 0.2;

    [JsonPropertyName("duplexPrice")]
    public double DuplexPrice { get; set; } = 0.3;

    [JsonPropertyName("pageRange")]
    public string PageRange { get; set; } = string.Empty;

    [JsonPropertyName("simplexPages")]
    public List<int> SimplexPages { get; set; } = new();
}

// ============================================================
// 响应模型（引擎 result 的强类型投影；未识别字段由 System.Text.Json 忽略）
// ============================================================

/// <summary><c>ping</c> 的 result。</summary>
public sealed class EnginePingResult
{
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("apiVersion")]
    public int ApiVersion { get; set; }

    [JsonPropertyName("ops")]
    public List<string> Ops { get; set; } = new();

    [JsonPropertyName("pid")]
    public int Pid { get; set; }
}

/// <summary>一张纸：a/b 为 1-based 页码，null = 该面空白。</summary>
public sealed class PlanSheet
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("a")]
    public int? A { get; set; }

    [JsonPropertyName("b")]
    public int? B { get; set; }

    [JsonPropertyName("rot")]
    public bool Rot { get; set; }
}

/// <summary>一趟里的一个槽位；page = null 表示空白占位页，sheet 为 0-based 纸索引。</summary>
public sealed class PassSlot
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("page")]
    public int? Page { get; set; }

    [JsonPropertyName("sheet")]
    public int Sheet { get; set; }

    [JsonPropertyName("rot")]
    public bool Rot { get; set; }
}

/// <summary>拆单后的文件计划（仅 fromPages 调用返回）。</summary>
public sealed class FilePlanJson
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("pages")]
    public List<int> Pages { get; set; } = new();

    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; }

    [JsonPropertyName("secondRotate")]
    public bool? SecondRotate { get; set; }
}

/// <summary><c>plan.duplex</c> 的 result。</summary>
public sealed class PlanDuplexResult
{
    [JsonPropertyName("sheets")]
    public List<PlanSheet> Sheets { get; set; } = new();

    [JsonPropertyName("firstPass")]
    public List<PassSlot> FirstPass { get; set; } = new();

    [JsonPropertyName("secondPass")]
    public List<PassSlot> SecondPass { get; set; } = new();

    [JsonPropertyName("sheetCount")]
    public int SheetCount { get; set; }

    [JsonPropertyName("blankSlotsFirst")]
    public int BlankSlotsFirst { get; set; }

    [JsonPropertyName("blankSlotsSecond")]
    public int BlankSlotsSecond { get; set; }

    [JsonPropertyName("copies")]
    public int Copies { get; set; }

    [JsonPropertyName("first")]
    public string First { get; set; } = string.Empty;

    [JsonPropertyName("reverseSecond")]
    public bool ReverseSecond { get; set; }

    [JsonPropertyName("notes")]
    public List<string> Notes { get; set; } = new();

    /// <summary>仅 <c>fromPages</c> 调用有值。</summary>
    [JsonPropertyName("filePlans")]
    public List<FilePlanJson>? FilePlans { get; set; }
}

/// <summary><c>sheets.count</c> 的 result。</summary>
public sealed class SheetsCountResult
{
    [JsonPropertyName("sheetCount")]
    public int SheetCount { get; set; }

    [JsonPropertyName("duplexSheets")]
    public int DuplexSheets { get; set; }

    [JsonPropertyName("singleSheets")]
    public int SingleSheets { get; set; }
}

/// <summary><c>price.calc</c> 的 result。</summary>
public sealed class PriceResult
{
    [JsonPropertyName("cost")]
    public double Cost { get; set; }

    [JsonPropertyName("formula")]
    public string Formula { get; set; } = string.Empty;
}

/// <summary><c>pdf.inspect</c> 的 args（只读检视一批 PDF）。</summary>
public sealed class PdfInspectRequest
{
    [JsonPropertyName("paths")]
    public List<string> Paths { get; set; } = new();

    /// <summary>单文件大小上限（字节）；null = 引擎默认 200 MB。</summary>
    [JsonPropertyName("maxBytes")]
    public long? MaxBytes { get; set; }

    /// <summary>单文件页数上限；null = 引擎默认 2000。</summary>
    [JsonPropertyName("maxPages")]
    public int? MaxPages { get; set; }

    /// <summary>单文件墙钟预算（秒）；null = 引擎默认 2s。</summary>
    [JsonPropertyName("timeoutSeconds")]
    public double? TimeoutSeconds { get; set; }
}

/// <summary>pdf.inspect 的逐文件错误（item 级，不会让整条请求失败）。</summary>
public sealed class PdfInspectItemError
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

/// <summary>pdf.inspect 的一条结果（永远是一条 item，出错也不抛）。</summary>
public sealed class PdfInspectItem
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("pages")]
    public int? Pages { get; set; }

    /// <summary>横向页（width &gt; height）的 1-based 页号，升序。</summary>
    [JsonPropertyName("landscapePages")]
    public List<int> LandscapePages { get; set; } = new();

    [JsonPropertyName("encrypted")]
    public bool Encrypted { get; set; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }

    [JsonPropertyName("error")]
    public PdfInspectItemError? Error { get; set; }
}

/// <summary><c>pdf.inspect</c> 的 result。</summary>
public sealed class PdfInspectResult
{
    [JsonPropertyName("items")]
    public List<PdfInspectItem> Items { get; set; } = new();
}
