using Hn.Core;

namespace Hn.Integration.Tests;

/// <summary>Phase 0 骨架占位：跨模块集成/影子对照测试落点（P1-04 起）。</summary>
public class IntegrationSkeletonTests
{
    [Fact]
    public void Skeleton_core_is_wired()
    {
        Assert.Contains("Hn.Core", typeof(CoreInfo).Assembly.GetName().Name, StringComparison.Ordinal);
    }
}
