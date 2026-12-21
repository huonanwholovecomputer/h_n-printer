namespace Hn.Core.Pricing;

/// <summary>复制价格/计费明细前的页数确认状态（硬规矩：页数未确认时不得把估算价当正式报价取号）。</summary>
public readonly record struct PriceCopyJobState(string DisplayName, bool PagesConfirmed);

/// <summary>对齐 Python MainWindow._price_copy_block_message / _unknown_page_count_names：所有文件页数均已知才允许复制价格或计费明细。</summary>
public static class PriceCopyGuard
{
    public static IReadOnlyList<string> UnknownNames(IEnumerable<PriceCopyJobState> jobs) =>
        jobs.Where(job => !job.PagesConfirmed)
            .Select(job => string.IsNullOrWhiteSpace(job.DisplayName) ? "(未命名)" : job.DisplayName.Trim())
            .ToList();

    public static string BlockMessage(IEnumerable<PriceCopyJobState> jobs, string action = "复制价格")
    {
        var names = UnknownNames(jobs);
        if (names.Count == 0) return "";
        var shown = string.Join("、", names.Take(3));
        var more = names.Count > 3 ? $" 等 {names.Count} 个文件" : "";
        return $"有 {names.Count} 个文件页数未确认（{shown}{more}；统计中、损坏或转换失败），价格暂无法确定，暂时不能{action}";
    }

    public static bool CanCopy(IEnumerable<PriceCopyJobState> jobs) => !jobs.Any(job => !job.PagesConfirmed);
}
