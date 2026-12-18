namespace Hn.Documents;

/// <summary>文档转换失败（安全拒绝/外部工具失败/超时/本地依赖缺失）；Message 为可直接展示的中文原因。</summary>
public class DocumentConversionException : Exception
{
    public DocumentConversionException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}
