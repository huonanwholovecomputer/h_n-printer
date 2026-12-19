using System.IO;
using Hn.Documents.Conversion;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--convert-doc &lt;输入&gt; &lt;输出pdf&gt;</c>（P1-03 产品诊断入口）：直接调用进程内 C# 转换门面，
/// 不经过 Python / Engine.Client / Hn.Engine.Client，不触碰打印机。
/// 可选：<c>--orientation auto|landscape|portrait</c>、<c>--libreoffice &lt;path&gt;</c>、<c>--wkhtmltopdf &lt;path&gt;</c>、
/// <c>--markdown-engine auto|wkhtmltopdf|browser|pandoc</c>、<c>--browser &lt;path&gt;</c>、<c>--pandoc &lt;path&gt;</c>。
/// 退出码：0 成功；1 转换失败（可读错误）；2 用法错误/缺参数。
/// </summary>
public static class DocumentConvertCommand
{
    public static int Run(IReadOnlyList<string> args, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        var flagIndex = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--convert-doc", StringComparison.OrdinalIgnoreCase))
            {
                flagIndex = i;
                break;
            }
        }

        if (flagIndex < 0 || args.Count < flagIndex + 3)
        {
            writer.WriteLine(
                "用法：--convert-doc <输入文件> <输出pdf> [--orientation auto|landscape|portrait] "
                + "[--libreoffice <soffice.exe>] [--wkhtmltopdf <wkhtmltopdf.exe>] "
                + "[--markdown-engine auto|wkhtmltopdf|browser|pandoc] [--browser <msedge.exe|chrome.exe>] [--pandoc <pandoc.exe>]");
            return 2;
        }

        var input = args[flagIndex + 1];
        var outputPdf = args[flagIndex + 2];
        var orientation = ArgumentValue(args, "--orientation") ?? "auto";
        var options = new DocumentConversionOptions
        {
            ImageOrientation = orientation,
            LibreOfficePath = ArgumentValue(args, "--libreoffice"),
            WkhtmltopdfPath = ArgumentValue(args, "--wkhtmltopdf"),
            MarkdownEngine = ArgumentValue(args, "--markdown-engine") ?? "auto",
            BrowserPath = ArgumentValue(args, "--browser"),
            PandocPath = ArgumentValue(args, "--pandoc"),
        };

        try
        {
            var result = DocumentConversionService.ConvertFileAsync(input, outputPdf, options).GetAwaiter().GetResult();
            if (result.Ok)
            {
                writer.WriteLine(
                    $"CONVERT OK engine={result.Engine} pages={result.PageCount} "
                    + $"removedRemoteRefs={result.RemovedRemoteRefs} out={Path.GetFullPath(result.OutputPath)}");
                return 0;
            }

            writer.WriteLine($"CONVERT FAILED code={result.Code ?? "UNKNOWN"} error={result.Error}");
            return 1;
        }
        catch (Exception exception)
        {
            writer.WriteLine("CONVERT FAILED code=EXCEPTION error=" + exception.Message);
            return 1;
        }
    }

    private static string? ArgumentValue(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
