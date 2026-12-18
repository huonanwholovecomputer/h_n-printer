using Xunit;

// 本测试集内有 GC/工作集/进程级内存断言（PdfInspectService 50 连检、100 页复用）；xUnit 默认按测试类并行，
// 其它类的托管分配会污染同进程的 GC.GetTotalMemory 断言。这里关闭类间并行，保持断言稳定（生产 PDFium 调用自身已全局串行）。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
