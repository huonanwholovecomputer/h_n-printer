namespace Hn.Core;

/// <summary>
/// 引擎契约版本与能力握手（C# 侧与 Python engine_cli.py 的 ping op 对齐）。
/// 纯常量，不依赖任何 Windows API —— Hn.Core 必须能在任何平台上测试。
/// </summary>
public static class CoreInfo
{
    /// <summary>壳与引擎之间的协议版本；任一侧不认即拒绝握手（不做隐式降级）。</summary>
    public const string ContractVersion = "1";

    /// <summary>本进程构建时间戳（UTC，ISO-8601），用于日志与"壳/引擎版本对不上"的排查。</summary>
    public static string BuildStamp { get; } =
        DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
}
