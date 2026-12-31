using System.Globalization;
using Hn.Core.Duplex;

namespace Hn.Core.Batching;

/// <summary>
/// 一份参与空白页率判定的文件（页号已应用页码范围、1-based、按文档顺序）。
///
/// 语义唯一真相：<c>local_print_tool/blank_split.py</c> 的 <c>FileEntry</c>。
/// <list type="bullet">
///   <item><description><c>Duplex=false</c> ⇒ 整份单面（每页各占一张纸）；</description></item>
///   <item><description><c>Duplex=true</c> 且 <c>SimplexPages</c> 非空 ⇒ 混排
///     （那几页单面，其余双面配对）—— 与 <c>manual_duplex.file_plans_for_pages</c>
///     同一口径，由 <see cref="ManualDuplexPlanner.FilePlansForPages"/> 切段；</description></item>
///   <item><description><c>BlockId</c> 非空 ⇒ 同一 id 的几份文件是一个「集合」整块
///     （<see cref="BlankSplit.BlocksFrom"/> 把它们当成一个单位排序，拆单时整块进同一组，
///     不会被劈成两段打）；空串 = 普通文件，自己就是一块。</description></item>
/// </list>
/// </summary>
public sealed record FileEntry
{
    /// <summary>
    /// 构造一份文件条目。<paramref name="pages"/> 与 <paramref name="simplexPages"/> 会
    /// 被快照成只读序列；<c>null</c> 按空序列处理（Python 侧 <c>or ()</c> 的宽容口径）。
    /// </summary>
    public FileEntry(
        string? label,
        IEnumerable<int>? pages = null,
        bool duplex = true,
        IEnumerable<int>? simplexPages = null,
        int copies = 1,
        string? blockId = "")
    {
        Label = label ?? string.Empty;
        Pages = pages is null ? Array.Empty<int>() : pages.ToArray();
        Duplex = duplex;
        SimplexPages = simplexPages is null ? Array.Empty<int>() : simplexPages.ToArray();
        Copies = copies;
        BlockId = blockId ?? string.Empty;
    }

    public string Label { get; init; }

    /// <summary>实际要打的 1-based 页码（按文档顺序）。</summary>
    public IReadOnlyList<int> Pages { get; init; }

    /// <summary>整份是否双面（<c>false</c> = 每页各占一张纸）。</summary>
    public bool Duplex { get; init; }

    /// <summary>混排时「要单面打印」的页集合（不在 <see cref="Pages"/> 里的会被自然忽略）。</summary>
    public IReadOnlyList<int> SimplexPages { get; init; }

    /// <summary>份数（<see cref="BlankSplit.Summarize"/> 按 <c>max(1, copies)</c> 归一）。</summary>
    public int Copies { get; init; }

    /// <summary>集合（捆绑）id；空串 = 普通文件，自己单独一块。</summary>
    public string BlockId { get; init; }

    /// <summary>
    /// 这份文件在纸叠里会不会用到纸的背面（= 是否属于「双面组」）：
    /// <c>bool(duplex) and len(pages) &gt; 1</c> —— 页数只有 1 页（或 0 页）时与「1 页必单面」
    /// 同一口径，不需要背面。
    /// </summary>
    public bool NeedsBackSide => Duplex && Pages.Count > 1;
}

/// <summary>
/// 一单的空白页统计（<c>blank_split.Stat</c>）。
/// 张数/空白张数只由 <see cref="ManualDuplexPlanner.BuildSheets"/> 的同一套摊纸口径数出来，
/// 本类型不另算配对。
/// </summary>
public sealed record BlankStat
{
    public BlankStat(
        int sheets,
        int blanks,
        int simplexSheets,
        int duplexSheets,
        IEnumerable<string>? simplexLabels = null,
        IEnumerable<string>? duplexLabels = null)
    {
        Sheets = sheets;
        Blanks = blanks;
        SimplexSheets = simplexSheets;
        DuplexSheets = duplexSheets;
        SimplexLabels = simplexLabels is null ? Array.Empty<string>() : simplexLabels.ToArray();
        DuplexLabels = duplexLabels is null ? Array.Empty<string>() : duplexLabels.ToArray();
    }

    /// <summary>纸叠总张数（已含份数）。</summary>
    public int Sheets { get; }

    /// <summary>至少有一面是空白的纸张数。</summary>
    public int Blanks { get; }

    /// <summary>「整份单面」那几份文件占的张数。</summary>
    public int SimplexSheets { get; }

    /// <summary>其余（双面 / 混排）文件占的张数。</summary>
    public int DuplexSheets { get; }

    /// <summary>单面组的文件 label（首次出现顺序、去重）。</summary>
    public IReadOnlyList<string> SimplexLabels { get; }

    /// <summary>双面组的文件 label（首次出现顺序、去重）。</summary>
    public IReadOnlyList<string> DuplexLabels { get; }

    /// <summary><c>blanks / sheets</c>；<c>sheets == 0</c> 时为 0（不除零）。</summary>
    public double Ratio => Sheets != 0 ? (double)Blanks / Sheets : 0.0;

    /// <summary>百分比数值（<c>ratio * 100</c>，不是 0–1）。</summary>
    public double Percent => Ratio * 100.0;

    /// <summary>有单面组也有双面组才谈得上「拆成两次」（只有一组时拆了也没意义）。</summary>
    public bool Splittable => SimplexLabels.Count > 0 && DuplexLabels.Count > 0;
}

/// <summary>
/// 打印顺序里的一块：一个集合（捆绑）的成员合成一块，普通文件自己一块。
/// <see cref="Id"/> 为空串时是「独块」（普通文件）。
/// </summary>
public sealed record Block
{
    public Block(string? id, IEnumerable<FileEntry>? entries)
    {
        Id = id ?? string.Empty;
        Entries = entries is null ? Array.Empty<FileEntry>() : entries.ToArray();
    }

    public string Id { get; }

    public IReadOnlyList<FileEntry> Entries { get; }

    /// <summary>整块都不需要纸的背面 ⇒ 可以整块排在双面块之前（打完就能取走）。</summary>
    public bool SimplexOnly => Entries.Count > 0 && !Entries.Any(e => e.NeedsBackSide);

    /// <summary>块名：取第一份文件的名字（日志与排序键都用它）。</summary>
    public string Label => Entries.Count > 0 ? Entries[0].Label : string.Empty;

    public int FileCount => Entries.Count;

    /// <summary>块内页数（不含份数；只用于排序与日志）。</summary>
    public int PageCount => Entries.Sum(e => e.Pages.Count);
}

/// <summary>
/// 空白页率判定与拆单块规划 —— 1:1 镜像 <c>local_print_tool/blank_split.py</c>（纯逻辑，可单测）。
///
/// 口径（唯一，别在调用方另算一套）：
/// <list type="bullet">
///   <item><description><c>blanks</c> = 纸叠里至少有一面是空白的纸张数（恒等于两趟空白槽位之和）；</description></item>
///   <item><description><c>sheets</c> = 纸叠总张数（含份数）；<c>ratio = blanks / sheets</c>；</description></item>
///   <item><description>比例阈值：无自动双面器（人工翻纸）默认 40%，自动双面机型默认 60%；
///     「达到或超过」触发（<c>ratio &gt;= threshold</c>），不是「超过才触发」；</description></item>
///   <item><description>张数阈值：空白页张数默认 ≥30 张（<see cref="BlankSplit.ThresholdBlanks"/>，两种机型共用）；
///     与比例阈值是「或」关系 —— 比例没到但空白背面总量够多（如 268 张里 60 张，22%）也触发；
///     比例阈值 0 关掉比例那一条，张数阈值 0 关掉张数那一条；</description></item>
///   <item><description>张数只走 <see cref="ManualDuplexPlanner.FilePlansForPages"/> +
///     <see cref="ManualDuplexPlanner.BuildSheets"/> 数出来，不在这里重写配对公式。</description></item>
/// </list>
///
/// <para>
/// <c>blank_split_interactive=False</c>（无人值守 / 自动化调用）**不在本类**体现：纯函数不读运行时
/// 状态、不弹框、不改任何开关（调用方判定为不拆即可）。Python 端的该开关只决定调用方在
/// <see cref="ShouldSplit"/> 为真之后**不执行拆单**、只记日志照旧整单一次打完 —— 拆单状态机与
/// 等取纸/扣出纸槽台账属于 worker / GUI 层，不在这个纯逻辑模块里。
/// </para>
///
/// <para>
/// 块规划（<see cref="BlocksFrom"/> / <see cref="PlanBlocks"/>）只决定**顺序**，不改页序也不改纸数：
/// 真正摊纸仍只走 manual_duplex / <see cref="Summarize"/>。调用方必须把块规划排在拆单与整单并批之前。
/// </para>
/// </summary>
public static class BlankSplit
{
    /// <summary>无自动双面器（人工翻纸）的默认阈值：40%。</summary>
    public const double ThresholdManual = 0.40;

    /// <summary>自动双面机型的默认阈值：60%。</summary>
    public const double ThresholdAuto = 0.60;

    /// <summary>空白页张数阈值（两种机型共用；不管比例，够多就拆）。</summary>
    public const int ThresholdBlanks = 30;

    /// <summary>
    /// 数一单的纸：总张数 / 有一面空白的张数 / 两个组各占多少张。
    ///
    /// 张数口径与真正打印时**同一条路**（<see cref="ManualDuplexPlanner.BuildSheets"/>，含份数）；
    /// 份数按每份自己算（<see cref="FileEntry.Copies"/>），最后把结果相加 —— 与「整批重复 N 次」
    /// 的结果相同。<c>pages</c> 为空（或 entries 为 null/空）的条目直接跳过；没有任何条目时返回
    /// 全零统计（不除零）。同一 label 只记第一次进对应组的 label 列表。
    /// </summary>
    public static BlankStat Summarize(IEnumerable<FileEntry>? entries)
    {
        var ents = new List<FileEntry>();
        if (entries is not null)
        {
            foreach (var e in entries)
            {
                if (e is not null && e.Pages.Count > 0)
                {
                    ents.Add(e);
                }
            }
        }

        if (ents.Count == 0)
        {
            return new BlankStat(0, 0, 0, 0);
        }

        var sheets = 0;
        var blanks = 0;
        var simplexSheets = 0;
        var duplexSheets = 0;
        var simplexLabels = new List<string>();
        var duplexLabels = new List<string>();
        foreach (var e in ents)
        {
            // Python: max(1, int(getattr(e, "copies", 1) or 1))：0 / 负数都落到 1 份。
            var copies = Math.Max(1, e.Copies);
            // Python _entries_to_plans([e])：duplex / simplex_pages 原样进 file_plans_for_pages
            // （second_rotate=None），再走 build_sheets；这里只调用同一个唯一真相。
            var plans = ManualDuplexPlanner.FilePlansForPages(
                e.Label, e.Pages, e.Duplex, e.SimplexPages, secondRotate: null);
            var sh = ManualDuplexPlanner.BuildSheets(plans, copies);
            sheets += sh.Count;
            blanks += sh.Count(s => s.SideA is null || s.SideB is null);
            if (!e.NeedsBackSide)
            {
                simplexSheets += sh.Count;
                if (!simplexLabels.Contains(e.Label))
                {
                    simplexLabels.Add(e.Label);
                }
            }
            else
            {
                duplexSheets += sh.Count;
                if (!duplexLabels.Contains(e.Label))
                {
                    duplexLabels.Add(e.Label);
                }
            }
        }

        return new BlankStat(sheets, blanks, simplexSheets, duplexSheets, simplexLabels, duplexLabels);
    }

    /// <summary>
    /// 是否该把这一单拆成「先单面 / 取走 / 再双面」两次。两条同时成立才拆：
    /// ① 单面组和双面组都存在（<see cref="BlankStat.Splittable"/>）；
    /// ② 空白够多：比例达标（<c>ratio &gt;= threshold</c>）或 张数达标（<c>blanks &gt;= minBlanks</c>）任一满足。
    /// <c>threshold &lt;= 0</c> 关掉比例触发，<c>minBlanks &lt;= 0</c> 关掉张数触发，两者都关不拆。
    /// </summary>
    public static bool ShouldSplit(BlankStat? stat, double threshold, int minBlanks = ThresholdBlanks)
        => Decide(stat, threshold, minBlanks);

    /// <summary>
    /// <see cref="ShouldSplit(BlankStat?, double, int)"/> 的 Python 宽容重载：
    /// 允许 <c>null</c>、字符串数字（如 <c>"0.60"</c>）等，按 Python <c>float(threshold)</c> 转换；
    /// 转换失败（TypeError / ValueError）时回落人工翻纸默认阈值 40%。负数 / 0 关掉对应触发条件。
    /// <paramref name="minBlanks"/> 按 Python <c>int(min_blanks)</c> 宽容转换，null 或转换失败回落默认 30 张。
    /// </summary>
    public static bool ShouldSplit(BlankStat? stat, object? threshold, object? minBlanks = null)
    {
        if (stat is null || !stat.Splittable)
        {
            return false;
        }

        var th = TryToDouble(threshold, out var parsed) ? parsed : ThresholdManual;
        var mb = ToMinBlanks(minBlanks);
        return Decide(stat, th, mb);
    }

    /// <summary>按机型取默认阈值（人工翻纸 40% / 自动双面 60%）。</summary>
    public static double ThresholdFor(bool autoDuplex) => autoDuplex ? ThresholdAuto : ThresholdManual;

    /// <summary>
    /// 给人看的一句话（对话框 / 日志共用）。<paramref name="stat"/> 为 null 或 <c>Sheets == 0</c>
    /// 时返回「没有可统计的纸张。」；百分比与阈值按 Python <c>%.0f</c> 四舍五入（银行家舍入、
    /// 固定 <see cref="CultureInfo.InvariantCulture"/>，不受当前系统区域影响）。
    /// 触发阈值按 Python 文案列出「比例 ≥40% 或 张数 ≥30 张」；0 关掉的一项不列，两项都关写「已关闭」。
    /// </summary>
    public static string Describe(BlankStat? stat, double threshold, int minBlanks = ThresholdBlanks)
    {
        if (stat is null || stat.Sheets == 0)
        {
            return "没有可统计的纸张。";
        }

        var parts = new List<string>();
        if (threshold > 0)
        {
            parts.Add("比例 ≥" + FormatFixed0(threshold * 100.0) + "%");
        }

        if (minBlanks > 0)
        {
            parts.Add("张数 ≥" + FormatInt(minBlanks) + " 张");
        }

        var condition = parts.Count > 0 ? string.Join(" 或 ", parts) : "已关闭";
        return "共 " + FormatInt(stat.Sheets) + " 张纸，其中 " + FormatInt(stat.Blanks)
            + " 张有一面是空白（空白页率 " + FormatFixed0(stat.Percent) + "%，触发阈值："
            + condition + "）。";
    }

    /// <summary>机型短句（日志 / 提示里用）：本机双面是「人工翻纸」还是「自动双面」。</summary>
    public static string ModeLabel(bool manualDuplex) => manualDuplex ? "人工翻纸" : "自动双面";

    /// <summary>
    /// 确认框第一行的「这一单…」—— 保证百分比**只出现一次**。
    /// <paramref name="hint"/> 为空/空白时用散数字兜底拼一句；已经带「这一单」开头（去首尾空白后）
    /// 不再重复加头；否则加「这一单」前缀。<paramref name="sheets"/>/<paramref name="blanks"/>
    /// 负数按 0 钳制，<paramref name="percent"/> 原样按 <c>%.0f</c> 格式化。
    /// </summary>
    public static string AskHead(string? hint, double percent, int sheets, int blanks)
    {
        var body = hint is null ? string.Empty : TrimPythonWhitespace(hint);
        if (body.Length == 0)
        {
            body = "共 " + FormatInt(Math.Max(0, sheets)) + " 张纸，其中 "
                + FormatInt(Math.Max(0, blanks)) + " 张有一面是空白（空白页率 "
                + FormatFixed0(percent) + "%）。";
        }

        return body.StartsWith("这一单", StringComparison.Ordinal) ? body : "这一单" + body;
    }

    /// <summary>
    /// 拆单确认框的三段话：<c>(怎么做, 好处, 代价)</c> —— 按机型说这台机器**真实**发生的事。
    /// 两种机型的纸数完全一样（空白背面在拆与不拆时都存在），都不说「省纸」。
    /// </summary>
    public static (string How, string Good, string Cost) SplitCopy(bool manualDuplex)
    {
        const string how = "拆成两次打：先打只需单面的那几个文件 → 你把这一叠取走 → 再打需要双面的文件。";
        if (manualDuplex)
        {
            return (
                how,
                "好处：单面那几份不必再陪着双面那叠白走第 2 趟，两叠也不会混在一起。",
                "代价：这一单会分成两段打印 —— 你要到机器前取一次纸，双面那叠打完还要翻一次纸。");
        }

        return (
            how + "这台打印机支持自动双面，双面文件一次成型、不用翻纸。",
            "好处：单面那叠先出来、可以先取走，不会和双面那叠混在一起。",
            "代价：这一单会分成两段打印，需要你到机器前取一次纸"
            + "（拆开只买「两叠不混」，纸一张不多、一张不少）。");
    }

    /// <summary>「单面那叠已打完」那句「接下来打什么」—— 按机型说清要不要翻纸。</summary>
    public static string PickupCopy(bool manualDuplex)
    {
        if (manualDuplex)
        {
            return "请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件（打完要翻一次纸）。";
        }

        return "请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件（自动双面，不用翻纸）。";
    }

    /// <summary>
    /// FileEntry 列表 → 块列表（**保持首次出现的顺序**）。同一 <see cref="FileEntry.BlockId"/>
    /// 的连续/不连续成员合成一块，位置取第一次出现的位置，块内成员按出现顺序追加；
    /// 空 BlockId 的文件各自成为一块独块。
    /// </summary>
    public static List<Block> BlocksFrom(IEnumerable<FileEntry>? entries)
    {
        var blocks = new List<Block>();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        if (entries is null)
        {
            return blocks;
        }

        foreach (var e in entries)
        {
            if (e is null)
            {
                continue;
            }

            var bid = e.BlockId ?? string.Empty;
            if (bid.Length == 0)
            {
                blocks.Add(new Block(string.Empty, new[] { e }));
                continue;
            }

            if (byId.TryGetValue(bid, out var at))
            {
                var old = blocks[at];
                blocks[at] = new Block(bid, old.Entries.Append(e));
            }
            else
            {
                byId[bid] = blocks.Count;
                blocks.Add(new Block(bid, new[] { e }));
            }
        }

        return blocks;
    }

    /// <summary>
    /// 按块规划排序：单面块（<see cref="Block.SimplexOnly"/>）**整体**置顶，
    /// 块与块之间保持**列表里的先后**（单面块内部、双面块内部、集合块都按列表原序，不按
    /// 文件数/页数/名字重排 —— 保持「文件列表顺序 = 打印顺序」不变量）。
    ///
    /// <paramref name="stat"/> 目前只用于上层日志/判断（保留参数让调用点显式传同一份口径，
    /// 与 Python 一致；传 <c>null</c> 也允许）。不修改传入列表。
    /// </summary>
    public static List<Block> PlanBlocks(BlankStat? stat, IEnumerable<Block>? blocks)
    {
        var single = new List<Block>();
        var other = new List<Block>();
        if (blocks is not null)
        {
            foreach (var block in blocks)
            {
                if (block is null)
                {
                    continue;
                }

                if (block.SimplexOnly)
                {
                    single.Add(block);
                }
                else
                {
                    other.Add(block);
                }
            }
        }

        single.AddRange(other);
        return single;
    }

    /// <summary>块规划的一行文案（日志 / 状态栏共用）。</summary>
    public static string DescribePlan(IEnumerable<Block>? blocks)
    {
        var items = new List<Block>();
        if (blocks is not null)
        {
            foreach (var b in blocks)
            {
                if (b is not null)
                {
                    items.Add(b);
                }
            }
        }

        if (items.Count == 0)
        {
            return "没有可规划的文件。";
        }

        var grouped = 0;
        var singles = 0;
        foreach (var b in items)
        {
            if (b.Id.Length > 0)
            {
                grouped++;
            }

            if (b.SimplexOnly)
            {
                singles++;
            }
        }

        var parts = new List<string> { FormattableString.Invariant($"共 {items.Count} 块") };
        if (grouped > 0)
        {
            parts.Add(FormattableString.Invariant($"其中 {grouped} 个集合"));
        }

        if (singles > 0)
        {
            parts.Add(FormattableString.Invariant($"单面块 {singles} 个已置顶"));
        }

        return string.Join("、", parts) + "。";
    }

    private static bool Decide(BlankStat? stat, double threshold, int minBlanks)
    {
        if (stat is null || !stat.Splittable)
        {
            return false;
        }

        var ratioHit = threshold > 0 && stat.Ratio >= threshold;
        var countHit = minBlanks > 0 && stat.Blanks >= minBlanks;
        return ratioHit || countHit;
    }

    /// <summary>Python <c>_as_min_blanks</c>：None / 坏值回落默认 30；允许 0 / 负数（= 关掉张数触发）。</summary>
    private static int ToMinBlanks(object? value)
    {
        switch (value)
        {
            case null:
                return ThresholdBlanks;
            case bool b:
                return b ? 1 : 0;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
                catch (OverflowException) { return ThresholdBlanks; }
            case float or double or decimal:
                var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) return ThresholdBlanks;
                if (d >= int.MaxValue) return int.MaxValue;
                if (d <= int.MinValue) return int.MinValue;
                return (int)Math.Truncate(d);
            case string s:
                var trimmed = TrimPythonWhitespace(s);
                if (trimmed.Length == 0 || trimmed.Contains('.') || !double.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNumber))
                {
                    return ThresholdBlanks;
                }

                if (double.IsNaN(parsedNumber) || double.IsInfinity(parsedNumber)) return ThresholdBlanks;
                if (parsedNumber >= int.MaxValue) return int.MaxValue;
                if (parsedNumber <= int.MinValue) return int.MinValue;
                return (int)parsedNumber;
            default:
                return ThresholdBlanks;
        }
    }

    private static string FormatInt(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Python <c>f"{value:.0f}"</c> 的等价格式：银行家舍入、固定小数点、NaN/Inf 小写。
    /// .NET 的 <c>F0</c> 在 .NET Core 3+ 同样是 half-to-even，负零输出 "-0"。
    /// </summary>
    private static string FormatFixed0(double value)
    {
        if (double.IsNaN(value))
        {
            return "nan";
        }

        if (double.IsPositiveInfinity(value))
        {
            return "inf";
        }

        if (double.IsNegativeInfinity(value))
        {
            return "-inf";
        }

        return value.ToString("F0", CultureInfo.InvariantCulture);
    }

    /// <summary>Python <c>str.strip()</c> 的空白集合（含 ASCII 1C–1F，.NET 的 Trim 不含它们）。</summary>
    private static string TrimPythonWhitespace(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsPythonWhitespace(text[start]))
        {
            start++;
        }

        while (end > start && IsPythonWhitespace(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    private static bool IsPythonWhitespace(char c)
        => char.IsWhiteSpace(c) || (c >= '\u001c' && c <= '\u001f');

    /// <summary>
    /// 复刻 Python <c>float(value)</c> 的常用宽容口径：数字、布尔（True=1/False=0）、
    /// 字符串数字（含数学形式、nan/inf/infinity、数字间下划线）；其它类型转换失败。
    /// </summary>
    private static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case null:
                result = 0.0;
                return false;
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case bool b:
                result = b ? 1.0 : 0.0;
                return true;
            case string s:
                return TryParsePythonFloat(s, out result);
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case short sh:
                result = sh;
                return true;
            case byte by:
                result = by;
                return true;
            case sbyte sb:
                result = sb;
                return true;
            case ushort us:
                result = us;
                return true;
            case uint ui:
                result = ui;
                return true;
            case ulong ul:
                result = ul;
                return true;
            default:
                result = 0.0;
                return false;
        }
    }

    private static bool TryParsePythonFloat(string text, out double value)
    {
        value = 0.0;
        var s = TrimPythonWhitespace(text);
        if (s.Length == 0)
        {
            return false;
        }

        var lower = s.ToLowerInvariant();
        switch (lower)
        {
            case "nan":
            case "+nan":
            case "-nan":
                value = double.NaN;
                return true;
            case "inf":
            case "+inf":
            case "infinity":
            case "+infinity":
                value = double.PositiveInfinity;
                return true;
            case "-inf":
            case "-infinity":
                value = double.NegativeInfinity;
                return true;
        }

        if (s.Contains('_', StringComparison.Ordinal))
        {
            var chars = new char[s.Length];
            var len = 0;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '_')
                {
                    // Python: 下划线只能在两个数字之间（1_0 合法，_1 / 1_ / 1__0 非法）。
                    if (i == 0 || i == s.Length - 1
                        || !char.IsAsciiDigit(s[i - 1]) || !char.IsAsciiDigit(s[i + 1]))
                    {
                        return false;
                    }

                    continue;
                }

                chars[len++] = s[i];
            }

            s = new string(chars, 0, len);
        }

        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
