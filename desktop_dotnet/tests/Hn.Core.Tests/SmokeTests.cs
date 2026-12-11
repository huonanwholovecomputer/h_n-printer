using Hn.Core;

namespace Hn.Core.Tests;

/// <summary>
/// T1 冒烟：项目引用链是通的（Hn.Core → tests），且契约版本非空。
/// 真正的核对用例在 Duplex/ 与 Pricing/ 下（T3/T4 写入）。
/// </summary>
public class SmokeTests
{
    [Fact]
    public void Core_is_reachable_from_test_project()
    {
        Assert.Equal("1", CoreInfo.ContractVersion);
        Assert.False(string.IsNullOrWhiteSpace(CoreInfo.BuildStamp));
    }
}
