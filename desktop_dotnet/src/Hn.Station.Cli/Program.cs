using System.Text;

namespace Hn.Station.Cli;

/// <summary>无头站点 CLI 入口：UTF-8 控制台、Ctrl+C 取消、退出码由 <see cref="StationCli"/> 决定。</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch
        {
            // 无控制台 / 重定向场景下设置编码可能失败，不影响业务输出
        }

        try
        {
            if (!Console.IsInputRedirected)
            {
                Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            }
        }
        catch
        {
            // 忽略控制台输入编码设置失败
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 进程退出阶段收到 Ctrl+C，忽略
            }
        };
        Console.CancelKeyPress += handler;
        try
        {
            return await StationCli.RunAsync(args, Console.Out, Console.Error, cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
