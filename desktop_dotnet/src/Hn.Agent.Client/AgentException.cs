namespace Hn.Agent.Client;

/// <summary>
/// agent API 调用失败的结构化错误。**不重试**：这是操作端，重试意味着可能重复出纸。
/// </summary>
public sealed class AgentException : Exception
{
    public AgentException(string code, string message, int? httpStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        HttpStatus = httpStatus;
    }

    /// <summary>协议错误码（<c>not_running</c> / <c>timeout</c> / <c>frozen</c> / <c>busy</c> …）。</summary>
    public string Code { get; }

    public int? HttpStatus { get; }
}

/// <summary>本地连接层码（不是服务端返回的 ok:false code）。</summary>
public static class AgentErrorCodes
{
    /// <summary>找不到 agent_api.json / 端口连不上 ⇒ Python 主程序没开或控制接口关了。</summary>
    public const string NotRunning = "not_running";

    /// <summary>请求超过超时时间（主程序被模态框挡住/正在打印）。</summary>
    public const string Timeout = "timeout";

    /// <summary>本地状态文件格式不对，无法得到端口/令牌。</summary>
    public const string BadState = "bad_state";

    /// <summary>打印安全闸门没打开（默认；出纸必须人工显式开启）。</summary>
    public const string PrintDisabled = "print_disabled";
}
