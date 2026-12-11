namespace Hn.Engine.Client;

/// <summary>
/// 引擎契约 v1 的错误码（见 desktop_dotnet/contract/engine-api.v1.md）。
/// 引擎自身只会产生 <see cref="BadRequest"/>；其余三个由客户端按故障位置判定。
/// </summary>
public static class EngineErrorCode
{
    /// <summary>引擎回了 ok:false：非法 JSON / 坏信封 / 未知 op / 参数不合法。</summary>
    public const string BadRequest = "BAD_REQUEST";

    /// <summary>可执行文件不存在或进程无法启动（含工作目录不存在）。</summary>
    public const string EngineNotFound = "ENGINE_NOT_FOUND";

    /// <summary>引擎在应答前退出，或 stdout 被关闭。</summary>
    public const string EngineDied = "ENGINE_DIED";

    /// <summary>超过 RequestTimeout 仍未收到响应帧；整棵进程树已被杀。</summary>
    public const string Timeout = "TIMEOUT";
}
