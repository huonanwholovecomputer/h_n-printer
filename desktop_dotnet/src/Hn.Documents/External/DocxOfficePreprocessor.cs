namespace Hn.Documents.External;

/// <summary>
/// Office 转换入口的 .docx 硬前置（所有引擎共用，COM/Word 与 LibreOffice 同一份净输入）：
///   1) 删除 TargetMode=External 外链/INCLUDEPICTURE 域（防 Word/WPS 打开时访问外网或 SMB）；
///   2) 修复字体列表族名（加固，失败不拦转换）；源文件只读不改；中间副本与最终副本由调用方清理。
/// </summary>
public static class DocxOfficePreprocessor
{
    public sealed record PreparedInput(string Path, string? TempPath);

    public static PreparedInput Prepare(string inputFull)
    {
        if (!string.Equals(Path.GetExtension(inputFull), ".docx", StringComparison.OrdinalIgnoreCase))
        {
            return new PreparedInput(inputFull, null);
        }

        var conversionInput = inputFull;
        string? tempPath = null;
        try
        {
            var strip = DocxExternalReferenceStripper.StripExternalReferences(inputFull);
            if (strip.CreatedTemp)
            {
                tempPath = strip.Path;
                conversionInput = strip.Path;
            }
        }
        catch (DocumentConversionException)
        {
            TryDelete(tempPath);
            throw;
        }

        try
        {
            var repair = DocxFontNameRepairer.Repair(conversionInput);
            if (repair.CreatedTemp)
            {
                var previous = tempPath;
                tempPath = repair.Path;
                conversionInput = repair.Path;
                if (previous is not null && !string.Equals(previous, repair.Path, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(previous);
                }
            }
        }
        catch (DocumentConversionException)
        {
            // 与 Python/LibreOffice 同口径：字体修复只是加固，失败按当前副本继续。
        }

        return new PreparedInput(conversionInput, tempPath);
    }

    public static void Cleanup(string? tempPath)
    {
        if (tempPath is not null)
        {
            TryDelete(tempPath);
        }
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理失败不影响转换结论
        }
    }
}
