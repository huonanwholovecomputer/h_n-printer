using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Hn.Core.Printing;

namespace Hn.Raster;

/// <summary>
/// 通用「每版 N 页」(N-up) PDF 矢量拼版（对齐 Python <c>nup_layout.build_nup_pdf</c>）：
///   · 用 PDFium form XObject（FPDF_NewXObjectFromPage → FPDF_NewFormObjectFromXObject）
///     把源页作为矢量 Form 嵌入新页，不经过任何栅格位图；
///   · 几何：源第一页矩形定方向 → NupLayout.Grid；sheet 短/长边、margin 12pt、gap 6pt、
///     每格等比 fit（keep proportion）并居中；每 N 页一个物理页；只含指定 page_indices；
///   · 原子写盘：先写同目录临时文件再 File.Move(overwrite)；
///   · 缓存入口按 NupLayout.CacheKey(sourceId, n, pageRange) 命名，相同 key 命中、不同
///     page_range 隔离。
/// </summary>
public static class NupPdfComposer
{
    public const double DefaultMarginPt = 12.0;
    public const double DefaultGapPt = 6.0;

    private const uint FpdfSaveNoIncremental = 2;

    /// <summary>
    /// 把源 PDF 的指定页按 N 页一版矢量拼成 <paramref name="outputPdfPath"/>（原子写盘），返回输出绝对路径。
    /// <paramref name="pageIndices"/> 为 0-based 源页索引；null=全部页；越界项被忽略；顺序保留（与 Python 一致）。
    /// pagesPerSheet ≤ 1 时直接返回源路径、不写文件（与 Python build_nup_pdf 一致）。
    /// </summary>
    public static string Compose(
        string sourcePdfPath,
        string outputPdfPath,
        int pagesPerSheet,
        IReadOnlyList<int>? pageIndices = null,
        double marginPt = DefaultMarginPt,
        double gapPt = DefaultGapPt)
    {
        if (string.IsNullOrWhiteSpace(sourcePdfPath))
        {
            throw new ArgumentException("源 PDF 路径不能为空", nameof(sourcePdfPath));
        }

        if (!File.Exists(sourcePdfPath))
        {
            throw new FileNotFoundException($"源 PDF 不存在：{sourcePdfPath}", sourcePdfPath);
        }

        if (marginPt < 0 || double.IsNaN(marginPt) || double.IsInfinity(marginPt))
        {
            throw new ArgumentOutOfRangeException(nameof(marginPt), "页边距必须为非负有限数");
        }

        if (gapPt < 0 || double.IsNaN(gapPt) || double.IsInfinity(gapPt))
        {
            throw new ArgumentOutOfRangeException(nameof(gapPt), "格间距必须为非负有限数");
        }

        var n = NupLayout.NormalizePagesPerSheet(pagesPerSheet);
        if (n <= 1)
        {
            return sourcePdfPath;
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            throw new ArgumentException("输出 PDF 路径不能为空", nameof(outputPdfPath));
        }

        var fullOutput = Path.GetFullPath(outputPdfPath);
        lock (PdfiumRuntime.SyncRoot)
        {
            PdfiumRuntime.EnsureInitialized();
            IntPtr dest = IntPtr.Zero;
            try
            {
                using var source = PdfiumHandle.Open(sourcePdfPath);
                var total = source.PageCount;
                if (total <= 0)
                {
                    throw new PdfRasterException("PDF_UNREADABLE", $"源 PDF 无页面：{sourcePdfPath}");
                }

                var indices = new List<int>();
                if (pageIndices is null)
                {
                    for (var i = 0; i < total; i++) indices.Add(i);
                }
                else
                {
                    foreach (var raw in pageIndices)
                    {
                        if (raw >= 0 && raw < total) indices.Add(raw);
                    }
                }

                if (indices.Count == 0)
                {
                    throw new InvalidOperationException("N-up 拼版没有可用页");
                }

                if (!TryGetPageSize(source, indices[0], out var firstW, out var firstH))
                {
                    throw new PdfRasterException("PDF_UNREADABLE", $"读取源页尺寸失败：第 {indices[0] + 1} 页");
                }

                if (!(firstW > 0) || float.IsNaN(firstW) || float.IsInfinity(firstW))
                {
                    firstW = 595f;
                }

                if (!(firstH > 0) || float.IsNaN(firstH) || float.IsInfinity(firstH))
                {
                    firstH = 842f;
                }

                var grid = NupLayout.Grid(n, firstW > firstH);
                var cols = Math.Max(1, grid.Cols);
                var rows = Math.Max(1, grid.Rows);
                var shortSide = Math.Min(firstW, firstH);
                var longSide = Math.Max(firstW, firstH);
                var sheetW = grid.Landscape ? longSide : shortSide;
                var sheetH = grid.Landscape ? shortSide : longSide;
                var innerW = Math.Max(10.0, sheetW - 2.0 * marginPt - gapPt * (cols - 1));
                var innerH = Math.Max(10.0, sheetH - 2.0 * marginPt - gapPt * (rows - 1));
                var cellW = innerW / cols;
                var cellH = innerH / rows;

                dest = PdfiumNative.FPDF_CreateNewDocument();
                if (dest == IntPtr.Zero)
                {
                    throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError(), "FPDF_CreateNewDocument 失败");
                }

                var sizeCache = new Dictionary<int, (float Width, float Height)>();
                var pageNum = 0;
                for (var start = 0; start < indices.Count; start += n)
                {
                    var groupCount = Math.Min(n, indices.Count - start);
                    var page = PdfiumNative.FPDFPage_New(dest, pageNum, sheetW, sheetH);
                    if (page == IntPtr.Zero)
                    {
                        throw new PdfiumOpenException((PdfiumError)PdfiumNative.FPDF_GetLastError(), $"FPDFPage_New({pageNum}) 失败");
                    }

                    try
                    {
                        for (var slot = 0; slot < groupCount; slot++)
                        {
                            var srcIdx = indices[start + slot];
                            if (!sizeCache.TryGetValue(srcIdx, out var size))
                            {
                                if (!TryGetPageSize(source, srcIdx, out var w, out var h))
                                {
                                    throw new PdfRasterException("PDF_UNREADABLE", $"读取源页尺寸失败：第 {srcIdx + 1} 页");
                                }

                                if (!(w > 0) || float.IsNaN(w) || float.IsInfinity(w)) w = firstW;
                                if (!(h > 0) || float.IsNaN(h) || float.IsInfinity(h)) h = firstH;
                                size = (w, h);
                                sizeCache[srcIdx] = size;
                            }

                            var xobj = PdfiumNative.FPDF_NewXObjectFromPage(dest, source.DocumentHandle, srcIdx);
                            if (xobj == IntPtr.Zero)
                            {
                                throw new PdfiumOpenException(
                                    (PdfiumError)PdfiumNative.FPDF_GetLastError(),
                                    $"FPDF_NewXObjectFromPage({srcIdx}) 失败");
                            }

                            var form = IntPtr.Zero;
                            try
                            {
                                form = PdfiumNative.FPDF_NewFormObjectFromXObject(xobj);
                                if (form == IntPtr.Zero)
                                {
                                    throw new PdfiumOpenException(
                                        (PdfiumError)PdfiumNative.FPDF_GetLastError(),
                                        $"FPDF_NewFormObjectFromXObject({srcIdx}) 失败");
                                }

                                // form 对象已持有 XObject 引用；关闭调用方句柄，避免泄漏（不能对其调 PageObj_Destroy）。
                                PdfiumNative.FPDF_CloseXObject(xobj);
                                xobj = IntPtr.Zero;

                                var row = slot / cols;
                                var col = slot % cols;
                                var x0 = marginPt + col * (cellW + gapPt);
                                var yTop = marginPt + row * (cellH + gapPt);
                                var scale = Math.Min(cellW / size.Width, cellH / size.Height);
                                var renderedW = size.Width * scale;
                                var renderedH = size.Height * scale;
                                var offsetX = x0 + (cellW - renderedW) / 2.0;
                                // PDF 坐标原点在左下：把「距顶边 yTop」换算成距底边的图像底边。
                                var offsetY = sheetH - (yTop + (cellH - renderedH) / 2.0) - renderedH;
                                var matrix = new PdfiumMatrix
                                {
                                    A = (float)scale,
                                    B = 0,
                                    C = 0,
                                    D = (float)scale,
                                    E = (float)offsetX,
                                    F = (float)offsetY,
                                };
                                if (PdfiumNative.FPDFPageObj_SetMatrix(form, ref matrix) == 0)
                                {
                                    throw new PdfiumOpenException(
                                        (PdfiumError)PdfiumNative.FPDF_GetLastError(),
                                        $"FPDFPageObj_SetMatrix({srcIdx}) 失败");
                                }

                                PdfiumNative.FPDFPage_InsertObject(page, form);
                                form = IntPtr.Zero; // 所有权交给页面，由页面负责释放
                            }
                            finally
                            {
                                if (form != IntPtr.Zero)
                                {
                                    PdfiumNative.FPDFPageObj_Destroy(form);
                                }

                                if (xobj != IntPtr.Zero)
                                {
                                    PdfiumNative.FPDF_CloseXObject(xobj);
                                }
                            }
                        }

                        if (PdfiumNative.FPDFPage_GenerateContent(page) == 0)
                        {
                            throw new PdfiumOpenException(
                                (PdfiumError)PdfiumNative.FPDF_GetLastError(),
                                $"FPDFPage_GenerateContent({pageNum}) 失败");
                        }
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }

                    pageNum++;
                }

                return SaveAtomically(dest, fullOutput);
            }
            catch (PdfiumOpenException exception)
            {
                throw new PdfRasterException("PDF_UNREADABLE", $"N-up 拼版失败：{exception.Message}", exception);
            }
            finally
            {
                if (dest != IntPtr.Zero)
                {
                    PdfiumNative.FPDF_CloseDocument(dest);
                }
            }
        }
    }

    /// <summary>
    /// 带缓存目录的 N-up 入口：按 <see cref="NupLayout.CacheKey"/>（sourceId + n + page_range）落缓存；
    /// 相同 key 且文件已存在直接命中；不同 page_range（或不同 sourceId/页数）生成不同缓存文件。
    /// <paramref name="sourceId"/> 为空时用源文件内容 SHA-256 前 16 字节（32 hex）作 id。
    /// </summary>
    public static string ComposeCached(
        string sourcePdfPath,
        string cacheDirectory,
        int pagesPerSheet,
        IReadOnlyList<int>? pageIndices = null,
        string? pageRange = null,
        string? sourceId = null,
        double marginPt = DefaultMarginPt,
        double gapPt = DefaultGapPt)
    {
        if (string.IsNullOrWhiteSpace(sourcePdfPath))
        {
            throw new ArgumentException("源 PDF 路径不能为空", nameof(sourcePdfPath));
        }

        if (!File.Exists(sourcePdfPath))
        {
            throw new FileNotFoundException($"源 PDF 不存在：{sourcePdfPath}", sourcePdfPath);
        }

        var n = NupLayout.NormalizePagesPerSheet(pagesPerSheet);
        if (n <= 1)
        {
            return sourcePdfPath;
        }

        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("缓存目录不能为空", nameof(cacheDirectory));
        }

        var dir = Path.GetFullPath(cacheDirectory);
        var id = string.IsNullOrWhiteSpace(sourceId) ? ComputeSourceId(sourcePdfPath) : sourceId.Trim();
        var keyRange = (pageRange ?? string.Empty).Trim();
        if (keyRange.Length == 0 && pageIndices is not null)
        {
            // page_range 未给但显式选了子集：把页索引纳入 key，避免不同子集共用同一缓存。
            var total = PdfRasterizer.GetPageCount(sourcePdfPath);
            var cleaned = pageIndices.Where(i => i >= 0 && i < total).ToList();
            if (cleaned.Count != pageIndices.Count || cleaned.Count != total || !cleaned.SequenceEqual(Enumerable.Range(0, total)))
            {
                keyRange = "pages:" + string.Join(",", pageIndices);
            }
        }

        var key = NupLayout.CacheKey(id, n, keyRange);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("无法生成 N-up 缓存键");
        }

        var cachePath = Path.Combine(dir, key + ".pdf");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
        {
            return cachePath;
        }

        Directory.CreateDirectory(dir);
        var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Compose(sourcePdfPath, temp, n, pageIndices, marginPt, gapPt);
            try
            {
                File.Move(temp, cachePath, overwrite: false);
            }
            catch (IOException) when (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
            {
                // 另一线程/进程已生成同一 key：丢弃本次临时件，命中既有缓存。
            }
            finally
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }

            return cachePath;
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    /// <summary>缓存文件路径（按 NupLayout.CacheKey 命名，不触磁盘）。</summary>
    public static string CachePath(
        string cacheDirectory,
        string sourceId,
        int pagesPerSheet,
        string? pageRange = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("缓存目录不能为空", nameof(cacheDirectory));
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            throw new ArgumentException("sourceId 不能为空", nameof(sourceId));
        }

        var key = NupLayout.CacheKey(sourceId, pagesPerSheet, pageRange);
        return Path.Combine(Path.GetFullPath(cacheDirectory), key + ".pdf");
    }

    private static bool TryGetPageSize(PdfiumHandle document, int index, out float width, out float height) =>
        document.TryGetPageSize(index, out width, out height);

    private static string ComputeSourceId(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static string SaveAtomically(IntPtr document, string fullOutput)
    {
        var directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var handle = GCHandle.Alloc(stream, GCHandleType.Normal);
                try
                {
                    unsafe
                    {
                        PdfiumFileWrite writer = default;
                        writer.Version = 1;
                        writer.WriteBlock = &WriteBlock;
                        writer.State = GCHandle.ToIntPtr(handle);
                        var ok = PdfiumNative.FPDF_SaveAsCopy(document, (IntPtr)(&writer), FpdfSaveNoIncremental);
                        if (ok == 0)
                        {
                            throw new PdfRasterException("OUTPUT_WRITE_FAILED", "FPDF_SaveAsCopy 失败");
                        }
                    }
                }
                finally
                {
                    handle.Free();
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullOutput, overwrite: true);
            tempPath = string.Empty;
            return fullOutput;
        }
        catch (IOException exception)
        {
            throw new PdfRasterException("OUTPUT_WRITE_FAILED", $"N-up PDF 写盘失败：{exception.Message}", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new PdfRasterException("OUTPUT_WRITE_FAILED", $"N-up PDF 写盘失败：{exception.Message}", exception);
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe int WriteBlock(PdfiumFileWrite* self, byte* data, uint size)
    {
        try
        {
            if (self == null || self->State == IntPtr.Zero) return 0;
            var handle = GCHandle.FromIntPtr(self->State);
            if (handle.Target is not Stream stream) return 0;
            stream.Write(new ReadOnlySpan<byte>(data, checked((int)size)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }
}
