using System.IO;
using Hn.LocalServer;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--settlement-server --data-dir &lt;dir&gt; [--port 0] [--token 文本] [--owner 名称] [--cloud-url URL] [--cloud-token token]</c>：
/// 仅用于 W4b 黑盒对账脚本（other/tests/verify_csharp_w4b_reconciliation.py）启动真实 C# LocalHttpHost 结算端点；
/// 打印 `SETTLEMENT_PORT=…` / `SETTLEMENT_TOKEN=…` 到 stdout 后等待 Ctrl+C/终止信号；不写真实用户数据（目录由调用方给临时目录）。
/// </summary>
public static class SettlementServeCommand
{
    public static int Run(IReadOnlyList<string> args)
    {
        var dataDir = Value(args, "--data-dir") ?? "";
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            Console.Error.WriteLine("SETTLEMENT USAGE: --data-dir 必填");
            return 2;
        }

        var options = new LocalSettlementOptions
        {
            Port = int.TryParse(Value(args, "--port"), out var port) ? port : 0,
            DataDirectory = dataDir,
            LaunchToken = Value(args, "--token") ?? "",
            OwnerName = Value(args, "--owner") ?? "",
            CloudApiUrl = Value(args, "--cloud-url") ?? "",
            CloudToken = Value(args, "--cloud-token") ?? "",
        };
        try
        {
            var server = LocalSettlementServer.StartAsync(options).GetAwaiter().GetResult();
            Console.Out.WriteLine("SETTLEMENT_PORT=" + server.Host.Port);
            Console.Out.WriteLine("SETTLEMENT_TOKEN=" + server.LaunchToken);
            Console.Out.WriteLine("SETTLEMENT_STATIC=" + server.StaticDirectory);
            Console.Out.Flush();
            var readyFile = Value(args, "--ready-file");
            if (!string.IsNullOrWhiteSpace(readyFile))
            {
                var text = $"port={server.Host.Port}\ntoken={server.LaunchToken}\nstatic={server.StaticDirectory}\n";
                var temp = readyFile + ".tmp";
                File.WriteAllText(temp, text, new System.Text.UTF8Encoding(false));
                File.Move(temp, readyFile, overwrite: true);
            }
            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                stop.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
            stop.Wait();
            Task.Run(async () => await server.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine("SETTLEMENT FAILED: " + exception.Message);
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
