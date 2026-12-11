using System.Text;
using Hn.Desktop.Batch;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// 引擎错误 → 中文人话（保留原始 code，绝不吞掉诊断信息）。
/// 四个契约错误码：ENGINE_NOT_FOUND / ENGINE_DIED / TIMEOUT / BAD_REQUEST；
/// 输入不合法走 [INPUT]；其余意外异常走 [UNEXPECTED]（界面仍然不崩）。
/// </summary>
public static class UiErrorText
{
    public static string Describe(Exception? exception) => exception switch
    {
        null => "[UNKNOWN] 未知错误（没有异常对象）。",
        PlanInputException input => "[INPUT] " + input.Message,
        EngineException engine => DescribeEngine(engine),
        _ => $"[UNEXPECTED] 未预期的异常：{exception.GetType().Name}：{exception.Message}",
    };

    public static string DescribeEngine(EngineException exception)
    {
        var human = exception.Code switch
        {
            EngineErrorCode.EngineNotFound =>
                "找不到可用的 Python 引擎：解释器路径或仓库根目录不对，进程无法启动。界面仍可继续操作；"
                + "请检查 HN_PYTHON 环境变量与仓库根（需含 local_print_tool/engine_cli.py）。",
            EngineErrorCode.EngineDied =>
                "引擎进程在应答前退出（常见原因：Python 依赖缺失、启动即报错）。下一次预演会自动重新拉起；"
                + "请把下面的 stderr 尾部发给维护者。",
            EngineErrorCode.Timeout =>
                "引擎在限定时间内没有响应，已强制结束整棵进程树（界面不会挂死）。请稍后重试；"
                + "若反复出现，请检查机器负载。",
            EngineErrorCode.BadRequest =>
                "引擎拒绝了这次请求：参数不合法（页码范围、份数、页数等）。请按下面的原始信息修正后重试。",
            _ => "引擎调用失败（未知错误码）。请把原始信息发给维护者。",
        };

        var builder = new StringBuilder();
        builder.Append('[').Append(exception.Code).Append("] ").Append(human);
        if (!string.IsNullOrWhiteSpace(exception.Message))
        {
            builder.Append(" 原始信息：").Append(exception.Message);
        }

        if (exception.ExitCode is int exitCode)
        {
            builder.Append("；退出码：").Append(exitCode);
        }

        if (!string.IsNullOrWhiteSpace(exception.StderrTail))
        {
            var tail = exception.StderrTail!;
            if (tail.Length > 400)
            {
                tail = tail[^400..];
            }

            builder.Append("；stderr 尾部：").Append(tail.Replace("\r", " ").Replace("\n", " "));
        }

        return builder.ToString();
    }
}
