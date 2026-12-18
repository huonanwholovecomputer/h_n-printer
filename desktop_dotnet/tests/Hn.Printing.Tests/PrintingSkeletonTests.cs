using Hn.Printing;

namespace Hn.Printing.Tests;

/// <summary>Phase 0 骨架占位：P1-02 起在此落 IPrintBackend 命令序列/能力/分块/翻纸/台账可红测试。</summary>
public class PrintingSkeletonTests
{
    [Fact]
    public void Skeleton_assembly_is_wired()
    {
        Assert.Equal("native-printing", AssemblyMarker.Role);
    }
}
