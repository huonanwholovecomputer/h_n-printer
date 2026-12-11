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

    /// <summary>
    /// <c>pdf.inspect</c> 的 item 级错误 → 行内中文人话（保留原 code，绝不静默留空）。
    /// code 见契约 §4.5：NOT_PDF / DIRECTORY / NOT_FOUND / BAD_PATH / TOO_LARGE /
    /// TOO_MANY_PAGES / ENCRYPTED / TIMEOUT / CORRUPT / ERROR。
    /// </summary>
    public static string DescribePdfInspect(string? code, string? detail)
    {
        var normalized = string.IsNullOrWhiteSpace(code) ? "ERROR" : code.Trim();
        var human = normalized switch
        {
            "NOT_PDF" => "不是 PDF 文件（扩展名不对），无法读取页数。",
            "DIRECTORY" => "这是目录，不是文件。",
            "NOT_FOUND" => "文件不存在（可能已被移动或删除）。",
            "BAD_PATH" => "路径不合法（需要绝对路径），无法读取页数。",
            "TOO_LARGE" => "文件超过 200 MB 上限，未读取页数。",
            "TOO_MANY_PAGES" => "页数超过 2000 页上限，未读取页数。",
            "ENCRYPTED" => "PDF 已加密（需要口令），引擎无法读取页数。",
            "TIMEOUT" => "解析超时（单份 2 秒预算），未读完页数。",
            "CORRUPT" => "PDF 已损坏或不是有效的 PDF，无法读取页数。",
            "ERROR" => "读取页数时发生未知错误。",
            _ => "读取页数失败（未识别的 item 错误码）。",
        };

        var builder = new StringBuilder();
        builder.Append('[').Append(normalized).Append("] ").Append(human);
        if (!string.IsNullOrWhiteSpace(detail))
        {
            builder.Append(" 详情：").Append(detail);
        }

        return builder.ToString();
    }
}
