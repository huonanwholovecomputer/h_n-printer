using System.IO;
using Hn.Desktop.Cloud;
using Hn.Persistence;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--abandon-remedy &lt;state-dir&gt; --remedy-id &lt;id&gt; [--note 文本]</c>：
/// 补救台账的**显式作废**入口（硬规矩 13）——转 abandoned、删除半成品 PDF；仅这时才按记录里的云端 task_id 报 print_fail。
/// 补打第 2 趟仍走 <see cref="RemedyReprintCommand"/>：只有补打成功 Resolve 才报 print_success。
/// </summary>
public static class RemedyAbandonCommand
{
    public static int Run(IReadOnlyList<string> args, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        var stateDir = Value(args, "--abandon-remedy");
        var id = Value(args, "--remedy-id");
        if (string.IsNullOrWhiteSpace(stateDir) || string.IsNullOrWhiteSpace(id))
        {
            writer.WriteLine("用法：--abandon-remedy <补救台账目录> --remedy-id <记录id> [--note <作废说明>]");
            return 2;
        }

        try
        {
            var note = Value(args, "--note") ?? "操作员显式作废";
            var saved = RemedyCloudOutcome.AbandonAndReportAsync(stateDir, id, note, log: message => writer.WriteLine("ABANDON CLOUD: " + message)).GetAwaiter().GetResult();
            if (saved is null)
            {
                writer.WriteLine($"ABANDON FAILED code=NOT_FOUND id={id}");
                return 1;
            }

            writer.WriteLine($"ABANDON OK id={saved.Id} state={saved.State}");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            writer.WriteLine("ABANDON FAILED code=REMEDY_ABANDON error=" + exception.Message.Replace('\r', ' ').Replace('\n', ' '));
            return 1;
        }
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }
}
