using System.IO;
using Hn.Agent;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// <c>--agent-server --data-dir &lt;dir&gt; [--token ...] [--ready-file ...]</c>：仅供 W6 黑盒对账/CLI 冒烟启动真实 C# AgentApiServer
/// （默认 AgentOpsService：全部 18 个业务 op，tabs.print 为 RecordOnly 安全闸门，不接触实体打印队列；状态只落调用方给的临时目录）。
/// </summary>
public static class AgentServeCommand
{
    public static int Run(IReadOnlyList<string> args)
    {
        var dataDir = Value(args, "--data-dir") ?? "";
        if (string.IsNullOrWhiteSpace(dataDir)) { Console.Error.WriteLine("AGENT USAGE: --data-dir 必填"); return 2; }
        try
        {
            Directory.CreateDirectory(dataDir);
            var stateFile = Path.Combine(dataDir, "agent_api.json");
            var token = Value(args, "--token") ?? AgentApiServer.GenerateToken();
            var version = Value(args, "--version") ?? "3.0.0-test";
            var ops = new AgentOpsService(new AgentOpsOptions { AppVersion = version, ConfigPath = Path.Combine(dataDir, "print_config.json"), MemberCount = 1 });
            var server = AgentApiServer.StartAsync(new AgentApiOptions { Token = token, StateFile = stateFile, Port = 0, AppVersion = version }, ops.Handlers()).GetAwaiter().GetResult();
            Console.Out.WriteLine("AGENT_PORT=" + server.Host.Port);
            Console.Out.WriteLine("AGENT_TOKEN=" + token);
            Console.Out.WriteLine("AGENT_STATE=" + stateFile);
            Console.Out.Flush();
            var readyFile = Value(args, "--ready-file");
            if (!string.IsNullOrWhiteSpace(readyFile))
            {
                var temp = readyFile + ".tmp";
                File.WriteAllText(temp, $"port={server.Host.Port}\ntoken={token}\nstate={stateFile}\n", new System.Text.UTF8Encoding(false));
                File.Move(temp, readyFile, overwrite: true);
            }
            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
            stop.Wait();
            Task.Run(async () => await server.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine("AGENT FAILED: " + exception.Message);
            return 1;
        }
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}
