namespace Hn.Core.Pricing;

/// <summary>
/// 页 → (双面张, 单面张) 的计费单元。
/// 与 <c>local_print_tool/manual_duplex.py</c> 的 <c>charge_units</c> 同源；
/// D2 合并进 <c>Hn.Core.Duplex</c>，见 STATE Handoff。
/// 语义：双面段每 2 页 = 1 张双面纸，段尾落单的 1 页 = 1 张单面纸（背面留空）；
/// 单面页每页 = 1 张单面纸；段与段之间绝不跨段配对。
/// </summary>
internal static class ChargeUnits
{
    /// <summary>页序列（文档顺序）+ 单面页集合 ⇒ (双面张数, 单面张数)。</summary>
    internal static (int DuplexSheets, int SimplexSheets) Compute(
        IReadOnlyList<int> pages,
        IReadOnlySet<int> simplexPages)
    {
        // 先按「是否单面」切成连续段（同 split_simplex_runs）。
        var runs = new List<(int Length, bool Single)>(pages.Count);
        foreach (var page in pages)
        {
            var single = simplexPages.Contains(page);
            if (runs.Count > 0 && runs[^1].Single == single)
            {
                runs[^1] = (runs[^1].Length + 1, single);
            }
            else
            {
                runs.Add((1, single));
            }
        }

        var duplexSheets = 0;
        var simplexSheets = 0;
        foreach (var (length, single) in runs)
        {
            if (single || length == 1)
            {
                // 单面段，以及掉到 1 页的「双面段」（物理上就是一张单面纸）。
                simplexSheets += length;
            }
            else
            {
                duplexSheets += length / 2;
                simplexSheets += length % 2;
            }
        }

        return (duplexSheets, simplexSheets);
    }
}
