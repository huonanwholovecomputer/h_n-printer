using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// P2-02 规则 15（忙队列不丢活 / 重启续打）的本机入口：<c>--queue-resume &lt;print_config.json&gt;</c>。
///   · 配合 <c>--print-file ... --queue-config &lt;print_config.json&gt;</c>：打印进程对
///     config 同目录 <c>print-active.lock</c> 持排他锁；第二份请求拿不到锁时**不丢活**，由
///     PrintFileCommand 落盘进 print_queue（resume=true）并返回 `PRINT QUEUED`；
///   · 本命令是独立的新进程（重启后的操作员动作）：先 `PrintQueueStore.Read` +
///     `BuildResumeView` 打印队列视图（受限/补救未结/缺路径批次标 canResume=False）；
///   · **绝不自动续打**：先输出 `QUEUE WAITING OPERATOR`，只接受显式 `go`（--operator-file 或
///     控制台/输入）；EOF/空输入/非 go 一律不打印（EOF 输出 `QUEUE RESUME DEFERRED`，队列保持不动），
///     只有 go 才逐 job 调 `PrintFileCommand`；全部成功后从 print_queue 移除该批（失败保留批次不丢活）。
///   · 只续打 simplex/auto/manual 的普通打印请求（job 保留 file_path/duplex/pages/copies/first/
///     printer/profiles 等字段）；默认 record-only，只有显式 --printer-backend win-gdi 才真实出纸。
/// </summary>
public static class QueueResumeCommand
{
    private const string Usage =
        "用法：--queue-resume <print_config.json> [--printer-backend win-gdi|record-only] [--printer <队列名>] "
        + "[--profiles <printer_profiles.json>] [--operator-file <go 文件>]";

    public static int Run(IReadOnlyList<string> args, TextWriter? output = null, TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var writer = output ?? Console.Out;
        var reader = input ?? Console.In;
        var flagIndex = IndexOf(args, "--queue-resume");
        if (flagIndex < 0 || flagIndex + 1 >= args.Count)
        {
            writer.WriteLine(Usage);
            return 2;
        }

        var configArg = args[flagIndex + 1];
        if (string.IsNullOrWhiteSpace(configArg) || configArg.StartsWith("--", StringComparison.Ordinal))
        {
            writer.WriteLine(Usage);
            return 2;
        }

        PrintBackendKind kind;
        string? operatorFile;
        try
        {
            kind = PrintFileCommand.ResolveBackendKind(
                Value(args, "--printer-backend"),
                Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv));
            operatorFile = Value(args, "--operator-file");
            if (operatorFile is not null && string.IsNullOrWhiteSpace(operatorFile))
            {
                throw new FormatException("--operator-file 不能为空白");
            }
        }
        catch (FormatException exception)
        {
            writer.WriteLine("QUEUE USAGE: " + exception.Message);
            writer.WriteLine(Usage);
            return 2;
        }

        var config = Path.GetFullPath(configArg);
        var backendName = kind == PrintBackendKind.WinGdi ? WinGdiPrintBackend.BackendSwitchValue : "record-only";
        try
        {
            var snapshot = PrintQueueStore.Read(config);
            if (!snapshot.Exists)
            {
                writer.WriteLine($"QUEUE STATE config=\"{config}\" items=0 exists=False readable=False");
                writer.WriteLine("QUEUE RESUME NONE eligible=0");
                return 0;
            }

            if (!snapshot.Readable || snapshot.Error is not null)
            {
                writer.WriteLine($"QUEUE FAILED code=UNREADABLE config=\"{config}\" error={Clean(snapshot.Error ?? "unreadable")}");
                return 1;
            }

            var view = PrintQueueStore.BuildResumeView(snapshot);
            writer.WriteLine($"QUEUE STATE config=\"{config}\" items={snapshot.Count} exists=True readable=True");
            foreach (var entry in view)
            {
                writer.WriteLine(
                    $"QUEUE ITEM id={entry.Batch.Id} resume={entry.Batch.Resume} canResume={entry.CanResume} "
                    + $"jobs={entry.Batch.Jobs.Count} blocked=\"{Clean(entry.BlockedReason ?? string.Empty)}\"");
                foreach (var job in entry.Jobs)
                {
                    writer.WriteLine(
                        $"QUEUE JOB batch={entry.Batch.Id} index={job.Index} display=\"{Clean(job.DisplayName)}\" "
                        + $"path=\"{Clean(job.FilePath)}\" resumable={job.Resumable} "
                        + $"remedyPending=\"{Clean(job.RemedyPending ?? string.Empty)}\"");
                }
            }

            writer.Flush();
            var eligible = view.FirstOrDefault(v => v.CanResume);
            if (eligible is null)
            {
                writer.WriteLine("QUEUE RESUME NONE eligible=0（没有可续打批次；受限批次保持原样，不自动出纸）");
                return 0;
            }

            writer.WriteLine(
                $"QUEUE WAITING OPERATOR batchId={eligible.Batch.Id} jobs={eligible.Batch.Jobs.Count} "
                + "message=\"重启/恢复后不自动续打；写入 go 才继续队列\"");
            writer.Flush();
            var decision = WaitForGo(writer, operatorFile, reader);
            if (!decision.Confirmed)
            {
                writer.WriteLine(
                    $"QUEUE RESUME DEFERRED batchId={eligible.Batch.Id} items={snapshot.Count} printed=0 "
                    + $"reason={(decision.Eof ? "eof" : "not_go")}");
                return 0;
            }

            var printerArg = Value(args, "--printer");
            var profilesArg = Value(args, "--profiles");
            var printed = 0;
            foreach (var jobState in eligible.Jobs)
            {
                if (!jobState.Resumable)
                {
                    writer.WriteLine(
                        $"QUEUE JOB SKIPPED batchId={eligible.Batch.Id} index={jobState.Index} blocked=\"{Clean(jobState.BlockedReason ?? string.Empty)}\"");
                    continue;
                }

                var jobEl = eligible.Batch.Jobs[jobState.Index];
                var jobArgs = BuildJobArgs(jobEl, kind, printerArg, profilesArg, operatorFile);
                if (jobArgs is null)
                {
                    writer.WriteLine($"QUEUE JOB FAILED batchId={eligible.Batch.Id} index={jobState.Index} exit=2 error=任务缺少 file_path；批次保留");
                    return 1;
                }

                writer.WriteLine(
                    $"QUEUE JOB START batchId={eligible.Batch.Id} index={jobState.Index} "
                    + $"display=\"{Clean(jobState.DisplayName)}\" backend={backendName}");
                writer.Flush();
                var code = PrintFileCommand.Run(jobArgs, writer, reader);
                if (code != 0)
                {
                    writer.WriteLine(
                        $"QUEUE JOB FAILED batchId={eligible.Batch.Id} index={jobState.Index} exit={code}；批次保留在队列，不丢活");
                    return 1;
                }

                printed++;
            }

            if (printed == 0)
            {
                writer.WriteLine($"QUEUE RESUME DEFERRED batchId={eligible.Batch.Id} items={snapshot.Count} printed=0 reason=no_resumable_jobs");
                return 0;
            }

            var removed = PrintQueueStore.Remove(config, eligible.Batch.Id);
            var after = PrintQueueStore.Read(config);
            writer.WriteLine(
                $"QUEUE RESUMED batchId={eligible.Batch.Id} jobs={printed} removed={removed} remaining={after.Count}");
            writer.Flush();
            return 0;
        }
        catch (FormatException exception)
        {
            writer.WriteLine("QUEUE USAGE: " + exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            writer.WriteLine($"QUEUE FAILED code=QUEUE_FAILED error={Clean(exception.Message)}");
            return 1;
        }
    }

    private static List<string>? BuildJobArgs(
        JsonElement job,
        PrintBackendKind kind,
        string? printerArg,
        string? profilesArg,
        string? operatorFile)
    {
        var filePath = ReadString(job, "file_path");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var args = new List<string>
        {
            "--print-file", filePath,
            "--printer-backend", kind == PrintBackendKind.WinGdi ? "win-gdi" : "record-only",
        };
        var duplex = ReadString(job, "duplex");
        if (!string.IsNullOrWhiteSpace(duplex))
        {
            args.Add("--duplex");
            args.Add(duplex);
        }

        if (ReadString(job, "pages") is { Length: > 0 } pages)
        {
            args.Add("--pages");
            args.Add(pages);
        }

        if (TryGetInt(job, "copies", out var copies) && copies > 0)
        {
            args.Add("--copies");
            args.Add(copies.ToString(CultureInfo.InvariantCulture));
        }

        if (ReadString(job, "first") is { Length: > 0 } first)
        {
            args.Add("--first");
            args.Add(first);
        }

        var printer = !string.IsNullOrWhiteSpace(printerArg) ? printerArg : ReadString(job, "printer");
        if (!string.IsNullOrWhiteSpace(printer))
        {
            args.Add("--printer");
            args.Add(printer);
        }

        var profiles = !string.IsNullOrWhiteSpace(profilesArg) ? profilesArg : ReadString(job, "profiles");
        if (!string.IsNullOrWhiteSpace(profiles))
        {
            args.Add("--profiles");
            args.Add(profiles);
        }

        if (!string.IsNullOrWhiteSpace(operatorFile))
        {
            args.Add("--operator-file");
            args.Add(operatorFile);
        }

        return args;
    }

    private static string? ReadString(JsonElement job, string name)
    {
        if (!job.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static bool TryGetInt(JsonElement job, string name, out int result)
    {
        result = 0;
        if (!job.TryGetProperty(name, out var value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetInt32(out result);
        }

        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static (bool Confirmed, bool Eof) WaitForGo(TextWriter writer, string? operatorFile, TextReader reader)
    {
        if (operatorFile is not null)
        {
            var path = Path.GetFullPath(operatorFile);
            writer.WriteLine($"PRINT WAITING OPERATOR stage=queue-resume file=\"{path}\" （写入 go）");
            writer.Flush();
            while (true)
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var text = File.ReadAllText(path).Trim();
                        if (text.Length > 0)
                        {
                            TryDeleteFile(path);
                            if (IsGo(text))
                            {
                                return (true, false);
                            }

                            writer.WriteLine($"PRINT WAITING OPERATOR stage=queue-resume 收到 '{Clean(text)}'，只有 go 才继续");
                            writer.Flush();
                            continue;
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                Thread.Sleep(200);
            }
        }

        while (true)
        {
            writer.WriteLine("PRINT WAITING OPERATOR stage=queue-resume 请输入 go 回车继续（EOF=保持排队不打印）");
            writer.Flush();
            var answer = reader.ReadLine();
            if (answer is null)
            {
                return (false, true);
            }

            if (IsGo(answer.Trim()))
            {
                return (true, false);
            }

            writer.WriteLine($"PRINT WAITING OPERATOR stage=queue-resume 收到 '{Clean(answer)}'，只有 go 才继续（不自动续打）");
            writer.Flush();
        }
    }

    private static bool IsGo(string text) =>
        text.Equals("go", StringComparison.OrdinalIgnoreCase)
        || text.Equals("继续", StringComparison.Ordinal)
        || text.Equals("继续队列", StringComparison.Ordinal);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? Value(IReadOnlyList<string> args, string name)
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

    private static string Clean(string message) => message.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
