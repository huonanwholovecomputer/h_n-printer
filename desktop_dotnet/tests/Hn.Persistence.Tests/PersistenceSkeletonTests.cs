using Hn.Persistence;

namespace Hn.Persistence.Tests;

/// <summary>Phase 0 骨架占位：P1 起在此落 [JsonExtensionData] 未知字段保真往返/原子写/备份回滚可红测试。</summary>
public class PersistenceSkeletonTests
{
    [Fact]
    public void Skeleton_assembly_is_wired()
    {
        Assert.Equal("persistence", AssemblyMarker.Role);
    }
}
