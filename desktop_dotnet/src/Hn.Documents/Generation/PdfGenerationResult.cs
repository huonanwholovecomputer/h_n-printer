namespace Hn.Documents.Generation;

/// <summary>PDF 生成结果。失败时不抛异常，而是返回 <see cref="Ok"/> = false、可读的 <see cref="Error"/> 与原始异常（如有）。</summary>
/// <param name="Ok">是否成功生成并写出文件。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
/// <param name="OutputPath">成功时的输出文件绝对路径。</param>
/// <param name="PageCount">成功时的 PDF 页数；失败时为 0。</param>
/// <param name="FontPath">成功时实际使用的字体文件路径。</param>
/// <param name="Failure">导致失败的异常对象（参数校验类失败可为 null）。</param>
public sealed record PdfGenerationResult(
    bool Ok,
    string? Error,
    string? OutputPath,
    int PageCount,
    string? FontPath,
    Exception? Failure = null)
{
    /// <summary>构造失败结果。</summary>
    public static PdfGenerationResult Fail(string error, Exception? failure = null)
        => new(false, error, null, 0, null, failure);
}
