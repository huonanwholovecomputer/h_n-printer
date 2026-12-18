using Hn.Desktop.ViewModels;

namespace Hn.Desktop.ViewModels.Tests;

/// <summary>Phase 0 骨架占位：ViewModel 是无 WPF 的纯项目，测试直接以 net10.0 无头运行。</summary>
public class ViewModelSkeletonTests
{
    [Fact]
    public void Skeleton_assembly_is_wired()
    {
        Assert.Equal("desktop-viewmodels", AssemblyMarker.Role);
    }
}
