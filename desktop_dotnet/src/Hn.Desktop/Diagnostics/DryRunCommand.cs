using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hn.Core.Pages;
using Hn.Desktop.Engine;
using Hn.Engine.Client;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>dry-run 清单里的一条槽位（第 1/2 趟各一条）。</summary>
public sealed class DryRunSlot
{
    /// <summary>趟：1 或 2。</summary>
    public int Pass { get; set; }

    /// <summary>该趟内的槽位序号（0-based，= 纸的叠序）。</summary>
    public int Index { get; set; }

    /// <summary>纸序号（0-based）。</summary>
    public int Sheet { get; set; }

    /// <summary>文档页码（1-based）；null = 空白占位（该趟这一格不放纸）。</summary>
    public int? Page { get; set; }

    /// <summary>这一面是否需要转 180°（来自引擎 plan.duplex 的 rot）。</summary>
    public bool Rotated { get; set; }

    /// <summary>产物相对路径（POSIX 分隔符）；空白槽为 null。</summary>
    public string? File { get; set; }

    public int? PixelWidth { get; set; }

    public int? PixelHeight { get; set; }
}

/// <summary>dry-run 的完整清单（落盘为 manifest.json）。</summary>
public sealed class DryRunManifest
{
    public string Pdf { get; set; } = string.Empty;

    public int PageCount { get; set; }

    public int[] Pages { get; set; } = Array.Empty<int>();

    public int Copies { get; set; }

    public string First { get; set; } = "odd";

    public bool ReverseSecond { get; set; }

    public bool SecondRotate180 { get; set; }

    public double Dpi { get; set; }

    public int SheetCount { get; set; }

    public int BlankSlotsFirst { get; set; }

    public int BlankSlotsSecond { get; set; }

    public string[] Notes { get; set; } = Array.Empty<string>();

    public List<DryRunSlot> Slots { get; set; } = new();

    public long RenderedFiles { get; set; }

    public long ElapsedMs { get; set; }

    /// <summary>恒为 false：dry-run 绝不调用任何打印 API。</summary>
    public bool PrintAttempted { get; set; }
}

/// <summary>
/// `--dry-run`：把 <c>plan.duplex</c> 的两趟计划**真的渲成 PNG**（落临时目录）+ 写 manifest.json。
///
/// 只证明三件事：引擎给出的页序、每槽的 180° 旋转、槽位数；**不打印、不转换、不碰 spooler**。
/// 单文件场景（页号就是文档页号）；多文件的页号偏移/分组留给后续，不在这里偷偷拼。
/// </summary>
public static class DryRunCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>执行 dry-run；返回清单（同时已写 <c>manifest.json</c>）。</summary>
    public static async Task<DryRunManifest> ExecuteAsync(
        EngineGateway gateway,
        string pdfPath,
        string outputDirectory,
        string? pageRange = "",
        int copies = 1,
        string first = "odd",
        bool reverseSecond = true,
        bool secondRotate180 = true,
        double dpi = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        // 引擎只接受绝对路径（契约 §4.5：相对路径逐条回 BAD_PATH），这里先归一，避免 CLI 用相对路径就报错。
        pdfPath = Path.GetFullPath(pdfPath);
        if (!File.Exists(pdfPath))
        {
            throw new FileNotFoundException($"PDF 不存在：{pdfPath}", pdfPath);
        }

        RasterGeometry.ValidateDpi(dpi);
        Directory.CreateDirectory(outputDirectory);

        var inspect = (await gateway
            .InspectPdfAsync(new[] { pdfPath }, cancellationToken)
            .ConfigureAwait(false)).Items.SingleOrDefault();
        if (inspect is null)
        {
            throw new InvalidOperationException("引擎没有返回 pdf.inspect 条目");
        }

        if (inspect.Error is { } inspectError)
        {
            throw new InvalidOperationException($"[{inspectError.Code}] {inspectError.Message}");
        }

        var pageCount = inspect.Pages ?? 0;
        if (pageCount <= 0)
        {
            throw new InvalidOperationException($"PDF 没有可渲染的页（pageCount={pageCount}）");
        }

        var pages = PageRange.SelectedPages(pageRange, pageCount);
        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"页码范围 {pageRange} 没有选中任何页");
        }

        var plan = await gateway.PlanAsync(
            new PlanDuplexRequest
            {
                Files = new List<PlanFileSpec>
                {
                    new() { Label = Path.GetFileName(pdfPath), Pages = pages.ToList() },
                },
                Copies = copies,
                First = first,
                ReverseSecond = reverseSecond,
                SecondRotate180 = secondRotate180,
            },
            cancellationToken).ConfigureAwait(false);

        var manifest = new DryRunManifest
        {
            Pdf = Path.GetFullPath(pdfPath),
            PageCount = pageCount,
            Pages = pages.ToArray(),
            Copies = plan.Copies,
            First = plan.First,
            ReverseSecond = plan.ReverseSecond,
            SecondRotate180 = secondRotate180,
            Dpi = dpi,
            SheetCount = plan.SheetCount,
            BlankSlotsFirst = plan.BlankSlotsFirst,
            BlankSlotsSecond = plan.BlankSlotsSecond,
            Notes = plan.Notes.ToArray(),
            PrintAttempted = false,
        };

        var stopwatch = Stopwatch.StartNew();
        RenderPass(manifest, plan.FirstPass, pass: 1, pdfPath, outputDirectory, dpi);
        RenderPass(manifest, plan.SecondPass, pass: 2, pdfPath, outputDirectory, dpi);
        stopwatch.Stop();

        manifest.ElapsedMs = stopwatch.ElapsedMilliseconds;
        manifest.RenderedFiles = manifest.Slots.Count(slot => slot.File is not null);

        var manifestPath = Path.Combine(outputDirectory, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            JsonSerializer.Serialize(manifest, JsonOptions),
            cancellationToken).ConfigureAwait(false);

        return manifest;
    }

    private static void RenderPass(
        DryRunManifest manifest,
        IReadOnlyList<PassSlot> slots,
        int pass,
        string pdfPath,
        string outputDirectory,
        double dpi)
    {
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index];
            var entry = new DryRunSlot
            {
                Pass = pass,
                Index = index,
                Sheet = slot.Sheet,
                Page = slot.Page,
                Rotated = slot.Rot,
            };

            if (slot.Page is int page)
            {
                var directory = Path.Combine(outputDirectory, $"pass{pass}");
                var fileName = $"pass{pass}-{index:D3}-sheet{slot.Sheet:D2}-p{page:D4}.png";
                var absolutePath = Path.Combine(directory, fileName);
                var info = PdfRasterizer.RenderPageToPng(
                    pdfPath,
                    page,
                    dpi,
                    absolutePath,
                    rotate180: slot.Rot);
                entry.File = $"pass{pass}/{fileName}";
                entry.PixelWidth = info.PixelWidth;
                entry.PixelHeight = info.PixelHeight;
            }

            manifest.Slots.Add(entry);
        }
    }
}
