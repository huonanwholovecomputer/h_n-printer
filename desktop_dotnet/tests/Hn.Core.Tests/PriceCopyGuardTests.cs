using Hn.Core.Pricing;

namespace Hn.Core.Tests;

public class PriceCopyGuardTests
{
    [Fact]
    public void Blocks_price_and_detail_copy_while_any_file_pages_unconfirmed()
    {
        var jobs = new[]
        {
            new PriceCopyJobState("TEST-ok.pdf", true),
            new PriceCopyJobState("TEST-pending.docx", false),
            new PriceCopyJobState("TEST-broken.pdf", false),
        };
        var price = PriceCopyGuard.BlockMessage(jobs, "复制价格");
        Assert.Contains("2 个文件页数未确认", price);
        Assert.Contains("TEST-pending.docx", price);
        Assert.Contains("暂时不能复制价格", price);
        Assert.False(PriceCopyGuard.CanCopy(jobs));
        var detail = PriceCopyGuard.BlockMessage(jobs, "复制计费明细");
        Assert.Contains("暂时不能复制计费明细", detail);
        Assert.False(PriceCopyGuard.CanCopy(jobs));
    }

    [Fact]
    public void Allows_copy_only_when_every_file_has_confirmed_pages()
    {
        var jobs = new[] { new PriceCopyJobState("TEST-a.pdf", true), new PriceCopyJobState("TEST-b.png", true) };
        Assert.True(PriceCopyGuard.CanCopy(jobs));
        Assert.Equal("", PriceCopyGuard.BlockMessage(jobs));
        Assert.Empty(PriceCopyGuard.UnknownNames(jobs));
    }
}
