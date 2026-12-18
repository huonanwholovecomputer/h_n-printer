namespace Hn.Backend.Tests;

/// <summary>Phase 0 骨架占位：Phase 4 后端路由/报文回放/权限测试落点。</summary>
public class BackendSkeletonTests
{
    [Fact]
    public void Backend_entry_assembly_is_wired()
    {
        Assert.Equal("Hn.Backend", typeof(Program).Assembly.GetName().Name);
    }
}
