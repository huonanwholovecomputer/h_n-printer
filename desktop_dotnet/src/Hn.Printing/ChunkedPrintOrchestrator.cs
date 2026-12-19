using Hn.Core.Batching;

namespace Hn.Printing;

/// <summary>
/// 分块打印编排（P1-02c 的纯编排部分）：把逐面序列按 <see cref="JobChunker"/> 切块，
/// 每块 StartDoc/EndDoc；块间调用后端 WaitChunkDrained（EnumJobs 语义）；硬红线错误原样上抛，
/// **绝不**换通道/降级/自动重打，已出纸后出错只停后续块并让异常带上已发面数。
/// </summary>
public static class ChunkedPrintOrchestrator
{
    public static PrintJobRunResult Execute(
        IPrintBackend backend,
        PrintJobSpec job,
        IReadOnlyList<PrintSide> sides,
        CancellationToken cancellationToken = default)
    {
        return Execute(backend, job, sides, frameProvider: null, cancellationToken);
    }

    /// <summary>
    /// 带逐面帧提供器（真实渲染路径）：非空页在送纸前由 <paramref name="frameProvider"/> 现场渲染一帧，
    /// 立即交给后端绘制并在返回后 Dispose（不跨页持有位图）；空白占位页不调用渲染器。
    /// </summary>
    public static PrintJobRunResult Execute(
        IPrintBackend backend,
        PrintJobSpec job,
        IReadOnlyList<PrintSide> sides,
        Func<PrintSide, RenderedPrintFrame?>? frameProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(sides);

        if (sides.Count == 0)
        {
            throw new PrintBackendException(PrintErrorCodes.RenderFailed, "没有任何面可打印（sides 为空）");
        }

        var spans = JobChunker.Plan(
            sides.Count, job.Duplex, job.ChunkSides, job.ChunkThreshold, job.SplitAllowed);
        var chunks = spans
            .Select((span, index) => new PrintChunkPlan(index, spans.Count, span.Start, span.End))
            .ToList();
        var drains = new List<DrainResult>();
        var pagesSent = 0;
        var chunksStarted = 0;
        var jobStarted = false;

        try
        {
            backend.BeginJob(job);
            jobStarted = true;
            for (var ci = 0; ci < chunks.Count; ci++)
            {
                var chunk = chunks[ci];
                chunksStarted++;
                backend.BeginChunk(chunk, job);
                try
                {
                    for (var sideIndex = chunk.StartSide; sideIndex < chunk.EndSide; sideIndex++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var side = sides[sideIndex];
                        RenderedPrintFrame? frame = null;
                        try
                        {
                            if (frameProvider is not null && !side.BlankPlaceholder)
                            {
                                frame = frameProvider(side);
                                if (frame is null || frame.IsDisposed)
                                {
                                    throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"第 {side.PageNumber} 页未生成有效渲染帧");
                                }
                            }

                            var command = new PrintPageCommand
                            {
                                ChunkIndex = chunk.Index,
                                TotalChunks = chunk.TotalChunks,
                                SideIndexInChunk = sideIndex - chunk.StartSide,
                                GlobalSideIndex = sideIndex,
                                Side = frame is null
                                    ? side
                                    : side with
                                    {
                                        PixelWidth = frame.Width,
                                        PixelHeight = frame.Height,
                                        CoverageMilli = frame.CoverageMilli ?? side.CoverageMilli,
                                    },
                                BitmapFormat = frame?.Format ?? (side.Monochrome ? PrintBitmapFormat.Mono1 : PrintBitmapFormat.Gray8),
                                PixelBytes = null,
                                PixelPointer = frame?.PixelPointer ?? IntPtr.Zero,
                                Stride = frame?.Stride ?? 0,
                                BitsPerPixel = frame?.BitsPerPixel ?? (side.Monochrome ? 1 : 8),
                                DrawWidth = frame?.DrawWidth ?? side.PixelWidth,
                                DrawHeight = frame?.DrawHeight ?? side.PixelHeight,
                            };
                            backend.PrintPage(command, job);
                            pagesSent++;
                        }
                        finally
                        {
                            frame?.Dispose();
                        }
                    }

                    backend.EndChunk(chunk, job);
                }
                catch (PrintBackendException exception) when (exception.IsHardStop || exception.PartialOutput)
                {
                    // 硬红线/已出纸：异常原样上抛，只补上本次已发面数（不吞、不改 Code、不继续后续块）。
                    SafeAbort(backend, job, exception.Code);
                    throw WithCounts(exception, pagesSent, chunksStarted);
                }
                catch (PrintBackendException exception)
                {
                    SafeAbort(backend, job, exception.Code);
                    throw WithCounts(exception, pagesSent, chunksStarted);
                }

                if (ci < chunks.Count - 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var drain = backend.WaitChunkDrained(chunk, job, cancellationToken);
                    drains.Add(drain);
                    if (drain.Stopped)
                    {
                        SafeAbort(backend, job, PrintErrorCodes.Stopped);
                        throw new PrintBackendException(PrintErrorCodes.Stopped, "操作员取消，停止后续分块", pagesSent, chunksStarted);
                    }

                    // timeout / unknown 属 fail-open（与 Python wait_print_queue_drained 同口径）：记进结果，继续下一块。
                    if (job.ChunkPauseMs > 0 && !backend.RecordOnly)
                    {
                        Thread.Sleep(job.ChunkPauseMs);
                    }
                }
            }

            backend.EndJob(job);
            return new PrintJobRunResult(sides.Count, pagesSent, chunks, drains);
        }
        catch (PrintBackendException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (jobStarted)
            {
                SafeAbort(backend, job, PrintErrorCodes.Stopped);
            }

            throw new PrintBackendException(PrintErrorCodes.Stopped, "打印被取消", pagesSent, chunksStarted);
        }
        catch (Exception exception)
        {
            if (jobStarted)
            {
                SafeAbort(backend, job, PrintErrorCodes.PrintFailed);
            }

            throw new PrintBackendException(
                PrintErrorCodes.PrintFailed,
                "打印编排失败：" + exception.Message,
                pagesSent,
                chunksStarted,
                innerException: exception);
        }
    }

    private static void SafeAbort(IPrintBackend backend, PrintJobSpec job, string reason)
    {
        try
        {
            backend.AbortJob(job, reason);
        }
        catch (Exception)
        {
            // 清理失败不能覆盖原始硬错误。
        }
    }

    private static PrintBackendException WithCounts(PrintBackendException exception, int pagesSent, int chunksStarted)
    {
        if (exception.PagesEmitted >= pagesSent && exception.ChunksStarted >= chunksStarted)
        {
            return exception;
        }

        return new PrintBackendException(
            exception.Code,
            exception.Message,
            Math.Max(exception.PagesEmitted, pagesSent),
            Math.Max(exception.ChunksStarted, chunksStarted),
            exception.Win32Error,
            exception);
    }
}
