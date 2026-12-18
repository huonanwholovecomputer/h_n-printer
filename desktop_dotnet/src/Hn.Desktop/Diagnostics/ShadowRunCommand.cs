using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hn.Core.Pages;
using Hn.Desktop.Engine;
using Hn.Engine.Client;
using Hn.Printing.ShadowRun;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--dry-run-shadow</c>（P1-04）：C# 全链路影子运行，产出 manifest.json（页序/槽位/旋转/张数/费用输入/
/// 渲染页 SHA 与尺寸/覆盖率）与 record-events.ndjson（RecordOnlyBackend 逐面审计）。不调用任何打印 API。
/// </summary>
public static class ShadowRunCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions NdjsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ShadowManifest Execute(
        string pdfPath,
        string outputDirectory,
        string? pageRange = "",
        int copies = 1,
        string first = "odd",
        bool reverseSecond = true,
        bool secondRotate180 = true,
        double dpi = 100,
        string modeText = "manual")
    {
        var fullPath = Path.GetFullPath(pdfPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"PDF 不存在：{fullPath}", fullPath);
        }

        using var gateway = EngineGateway.CreateDefault();
        var inspect = gateway.InspectPdfAsync(new[] { fullPath }).GetAwaiter().GetResult().Items.Single();
        if (inspect.Error is { } error)
        {
            throw new InvalidOperationException($"[{error.Code}] {error.Message}");
        }

        var pageCount = inspect.Pages ?? 0;
        var selected = PageRange.SelectedPages(pageRange, pageCount);
        if (selected.Count == 0)
        {
            throw new InvalidOperationException($"页码范围 {pageRange} 没有选中任何页");
        }

        var mode = modeText.Trim().ToLowerInvariant() switch
        {
            "manual" => ShadowPrintMode.ManualTwoPass,
            "auto" => ShadowPrintMode.AutoDuplex,
            "simplex" => ShadowPrintMode.Simplex,
            _ => throw new ArgumentException($"未知 shadow 模式：{modeText}（可选 manual/auto/simplex）", nameof(modeText)),
        };
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = fullPath,
            Pages = selected,
            Copies = Math.Max(1, copies),
            First = first,
            ReverseSecond = reverseSecond,
            SecondRotate180 = secondRotate180,
            Dpi = dpi,
            Mode = mode,
        });
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllText(
            Path.Combine(outputDirectory, "manifest.json"),
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(false));
        File.WriteAllLines(
            Path.Combine(outputDirectory, "record-events.ndjson"),
            manifest.Events.Select(evt => JsonSerializer.Serialize(evt, NdjsonOptions)),
            new UTF8Encoding(false));
        return manifest;
    }
}
