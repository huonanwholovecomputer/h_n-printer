namespace Hn.Engine.Client;

/// <summary>
/// 引擎调用失败。所有失败都走这一种异常 + 结构化 <see cref="Code"/>，
/// 调用方按错误码分流即可（不要靠异常消息文本判断）。
/// </summary>
public sealed class EngineException : Exception
{
    public EngineException(
        string code,
        string message,
        string? stderrTail = null,
        int? exitCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        StderrTail = stderrTail;
        ExitCode = exitCode;
    }

    /// <summary>错误码，取值见 <see cref="EngineErrorCode"/>。</summary>
    public string Code { get; }

    /// <summary>引擎 stderr 的尾部（仅 ENGINE_DIED / TIMEOUT 等故障可能有），用于排查。</summary>
    public string? StderrTail { get; }

    /// <summary>引擎进程退出码（进程还没退出时为 null）。</summary>
    public int? ExitCode { get; }
}
