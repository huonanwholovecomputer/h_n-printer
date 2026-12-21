namespace Hn.Documents.Tests;

/// <summary>
/// ExternalConverterTests 断言系统临时目录里 _hn_noref_*.docx 全局计数不增长；该断言依赖没有其他测试类并行创建
/// 同类临时文件，因此用 xUnit 非并行 collection 稳定隔离（不放宽/删除原断言）。
/// </summary>
[CollectionDefinition("ExternalConverterTempIsolation", DisableParallelization = true)]
public sealed class ExternalConverterTempCollection;
