namespace Hn.Raster;

/// <summary>光栅化的失败分类（UI / dry-run 日志用它给人话，不靠异常文本猜）。</summary>
public sealed class PdfRasterException : Exception
{
    public PdfRasterException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    /// <summary>稳定错误码：PDF_NOT_FOUND / PDF_UNREADABLE / PAGE_OUT_OF_RANGE / OUTPUT_WRITE_FAILED。</summary>
    public string Code { get; }
}
