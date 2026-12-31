namespace Hn.Core.Duplex;

/// <summary>
/// 手动双面页序规划（纯逻辑，不碰 Windows / 打印机 / 文件系统）。
///
/// 语义唯一真相：<c>local_print_tool/manual_duplex.py</c>。页码全程 1-based；
/// 只有纸张序号（<see cref="PassSlot.SheetIndex"/>）与槽位顺序是 0-based。
/// 打印侧只负责按本计划渲染，不得另算一套配对/页序。
/// </summary>
public static class ManualDuplexPlanner
{
    /// <summary>第 1 趟打后一面（偶数页）的镜像约定。</summary>
    public const string FirstEven = "even";

    /// <summary>第 1 趟打前一面（奇数页）的默认约定。</summary>
    public const string FirstOdd = "odd";

    /// <summary>
    /// 把整批文件摊成「纸张」列表（按第 1 趟的进纸/印刷顺序）。
    ///
    /// 双面文件：第 k 张纸 = (pages[2k], pages[2k+1])，页数为奇数时最后一张的 SideB = null。
    /// 单面文件：每页各占一张纸 = (page, null) —— 不能把两页配到一张纸上。
    /// 多份：整批重复 copies 次；<paramref name="defaultRotate"/> 是文件自己没指定时的第 2 面补偿。
    /// </summary>
    public static List<Sheet> BuildSheets(
        IReadOnlyList<FilePlan> files,
        int copies = 1,
        bool defaultRotate = false,
        bool collate = true)
    {
        var repeat = Math.Max(1, copies);
        var singleCopySheets = new List<Sheet>();
        foreach (var fp in files)
        {
            var pages = fp.Pages;
            if (pages is null || pages.Count == 0)
            {
                continue;
            }

            var rot = fp.SecondRotate is null ? defaultRotate : fp.SecondRotate.Value;
            var colorMode = fp.ColorMode ?? string.Empty;
            if (fp.Duplex)
            {
                for (var i = 0; i < pages.Count; i += 2)
                {
                    var sideB = i + 1 < pages.Count ? pages[i + 1] : (int?)null;
                    singleCopySheets.Add(new Sheet(fp.Label, pages[i], sideB, rot, colorMode));
                }
            }
            else
            {
                foreach (var page in pages)
                {
                    singleCopySheets.Add(new Sheet(fp.Label, page, null, rot, colorMode));
                }
            }
        }

        if (singleCopySheets.Count == 0)
        {
            return new List<Sheet>();
        }

        var sheets = new List<Sheet>();
        if (collate || repeat <= 1)
        {
            // 对照（或只有一份）：整批文件按份重复（1,2,3 1,2,3）。
            for (var c = 0; c < repeat; c++)
            {
                sheets.AddRange(singleCopySheets);
            }

            return sheets;
        }

        // 非对照：每张物理纸连续重复 repeat 次（1,1 2,2 3,3）；正反两面同属这张纸。
        foreach (var sheet in singleCopySheets)
        {
            for (var c = 0; c < repeat; c++)
            {
                sheets.Add(sheet);
            }
        }

        return sheets;
    }

    /// <summary>
    /// 给出两趟打印计划（本类入口）。
    /// <paramref name="first"/> 只接受 <c>"odd"</c> / <c>"even"</c>，其它值抛 <see cref="ArgumentException"/>。
    /// 第 1 趟 rotate 恒为 false；第 2 趟 rotate = 该张纸的 RotateSecond；<paramref name="reverseSecond"/>
    /// 为 true 时第 2 趟整体反转。注意：旋转与页序/配对/叠序无关。
    /// </summary>
    public static PrintPlan PlanPasses(
        IReadOnlyList<FilePlan> files,
        int copies = 1,
        string first = FirstOdd,
        bool reverseSecond = true,
        bool secondRotate180 = true,
        bool collate = true)
    {
        if (first != FirstEven && first != FirstOdd)
        {
            throw new ArgumentException(
                $"first 只能是 '{FirstEven}' 或 '{FirstOdd}'，收到 {Format(first)}",
                nameof(first));
        }

        var sheets = BuildSheets(files, copies, secondRotate180, collate);
        var firstPass = new List<PassSlot>(sheets.Count);
        var secondPass = new List<PassSlot>(sheets.Count);
        for (var idx = 0; idx < sheets.Count; idx++)
        {
            var sheet = sheets[idx];
            // "even" 约定：第 1 趟打 side_b（双面文件的偶数页 / 单面文件的空白面）。
            var (head, tail) = first == FirstEven
                ? (sheet.SideB, sheet.SideA)
                : (sheet.SideA, sheet.SideB);
            // 第 1 趟永远不转（补偿只针对"翻纸后的那一面"）。
            firstPass.Add(new PassSlot(sheet.Label, head, idx, false, sheet.ColorMode ?? string.Empty));
            secondPass.Add(new PassSlot(sheet.Label, tail, idx, sheet.RotateSecond, sheet.ColorMode ?? string.Empty));
        }

        if (reverseSecond)
        {
            secondPass.Reverse();
        }

        var plan = new PrintPlan(
            sheets,
            firstPass,
            secondPass,
            copies: Math.Max(1, copies),
            first: first,
            reverseSecond: reverseSecond);

        if (sheets.Count == 0)
        {
            plan.Notes.Add("⚠ 没有任何页面可打（pages 全空？）");
        }
        else if ((firstPass.Count > 0 && firstPass.All(s => s.Page is null))
                 || (secondPass.Count > 0 && secondPass.All(s => s.Page is null)))
        {
            // 某一趟整体没有内容 = 整批都是单面文件（那趟纯空白，白走一遍纸）。
            plan.Notes.Add("⚠ 整批都是单面文件：其中一趟全是空白占位页（白走一遍纸）——"
                           + "这种情况应直接单面打印，不要走手动双面流程。");
        }

        return plan;
    }

    /// <summary>
    /// 把单个文件（或一段 FilePlan）按份数与「对照/非对照」展开成逐份/逐张 FilePlan 列表
    /// —— 逐字镜像 Python <c>manual_duplex.expand_plans_for_copies</c>：
    ///   · collate=true：整批按份重复，label 加“（第 N 份）”（空 label 为“第 N 份”）；
    ///   · collate=false：双面按 2 页一组（尾单页降为 simplex）、单面按 1 页一组，每组连续重复 copies 次；
    ///   · 保留 duplex / second_rotate / color_mode。
    /// </summary>
    public static List<FilePlan> ExpandPlansForCopies(
        IReadOnlyList<FilePlan> plans,
        int copies = 1,
        bool collate = true)
    {
        if (plans is null || plans.Count == 0)
        {
            return new List<FilePlan>();
        }

        var nCopies = Math.Max(1, copies);
        if (nCopies <= 1)
        {
            return plans.ToList();
        }

        if (collate)
        {
            var outPlans = new List<FilePlan>(plans.Count * nCopies);
            for (var ci = 0; ci < nCopies; ci++)
            {
                foreach (var fp in plans)
                {
                    var label = string.IsNullOrEmpty(fp.Label)
                        ? $"第{ci + 1}份"
                        : $"{fp.Label}（第{ci + 1}份）";
                    outPlans.Add(new FilePlan(
                        label,
                        fp.Pages?.ToList() ?? new List<int>(),
                        fp.Duplex,
                        fp.SecondRotate,
                        fp.ColorMode ?? string.Empty));
                }
            }

            return outPlans;
        }

        var expanded = new List<FilePlan>();
        foreach (var fp in plans)
        {
            var pages = fp.Pages?.ToList() ?? new List<int>();
            if (pages.Count == 0)
            {
                continue;
            }

            if (fp.Duplex)
            {
                for (var i = 0; i < pages.Count; i += 2)
                {
                    var pair = pages.GetRange(i, Math.Min(2, pages.Count - i));
                    var subDuplex = pair.Count > 1;
                    var subPlan = new FilePlan(
                        fp.Label, pair, subDuplex, fp.SecondRotate, fp.ColorMode ?? string.Empty);
                    for (var c = 0; c < nCopies; c++)
                    {
                        expanded.Add(subPlan);
                    }
                }
            }
            else
            {
                foreach (var page in pages)
                {
                    var subPlan = new FilePlan(
                        fp.Label, new List<int> { page }, false, fp.SecondRotate, fp.ColorMode ?? string.Empty);
                    for (var c = 0; c < nCopies; c++)
                    {
                        expanded.Add(subPlan);
                    }
                }
            }
        }

        return expanded;
    }

    /// <summary>
    /// 第 2 趟内容要不要旋转 180°：由纸路径（<paramref name="secondRotate180"/>，实测值）与装订方向
    /// （<paramref name="duplexMode"/>，<c>long-edge</c> / <c>short-edge</c>）共同决定。只决定"转不转"，
    /// 不影响页序/配对/叠序。
    /// </summary>
    public static bool RotateSecondFor(bool secondRotate180, string? duplexMode = "")
    {
        var mode = string.IsNullOrEmpty(duplexMode) ? "long-edge" : duplexMode;
        var longEdge = mode != "short-edge";
        return longEdge ? secondRotate180 : !secondRotate180;
    }

    /// <summary>验收用：这批页码应该形成的纸张配对 (side_a, side_b) 序列。</summary>
    public static List<(int? SideA, int? SideB)> ExpectedPairs(IEnumerable<int>? pages, bool duplex = true)
    {
        var file = new FilePlan(string.Empty, pages?.ToList() ?? new List<int>(), duplex);
        return BuildSheets(new[] { file }).Select(s => (s.SideA, s.SideB)).ToList();
    }

    /// <summary>
    /// 把有序页序列按"该页是否单面"切成连续段 → [(页列表, 是否双面)]。
    /// 单页的段 Duplex=False；双面段掉到 1 页时也返回 False（与单面纸物理上同一件事）。
    /// </summary>
    public static IReadOnlyList<SimplexRun> SplitSimplexRuns(
        IEnumerable<int>? pages,
        IEnumerable<int>? simplexPages = null)
    {
        var simplex = new HashSet<int>(simplexPages ?? Enumerable.Empty<int>());
        var runs = new List<List<int>>();
        var singleFlags = new List<bool>();
        foreach (var page in pages ?? Enumerable.Empty<int>())
        {
            var single = simplex.Contains(page);
            if (runs.Count > 0 && singleFlags[^1] == single)
            {
                runs[^1].Add(page);
            }
            else
            {
                runs.Add(new List<int> { page });
                singleFlags.Add(single);
            }
        }

        var result = new List<SimplexRun>(runs.Count);
        for (var i = 0; i < runs.Count; i++)
        {
            result.Add(new SimplexRun(runs[i], !singleFlags[i] && runs[i].Count > 1));
        }

        return result;
    }

    /// <summary>
    /// 一份文件 → 进 <see cref="PlanPasses"/> 的 <see cref="FilePlan"/> 列表（封面单独打印的唯一入口）。
    /// <paramref name="duplex"/> 为 false 或 <paramref name="simplexPages"/> 为空 ⇒ 照旧一条计划；
    /// 全段都双面 ⇒ 一条；否则按 <see cref="SplitSimplexRuns"/> 逐段展开（每条都带同一 label）。
    /// </summary>
    public static List<FilePlan> FilePlansForPages(
        string label,
        IEnumerable<int>? pages,
        bool duplex = true,
        IEnumerable<int>? simplexPages = null,
        bool? secondRotate = null,
        string? colorMode = null)
    {
        var pageList = pages?.ToList() ?? new List<int>();
        if (pageList.Count == 0)
        {
            return new List<FilePlan>();
        }

        var cm = colorMode ?? string.Empty;
        if (!duplex)
        {
            return new List<FilePlan> { new(label, pageList, false, secondRotate, cm) };
        }

        var runs = SplitSimplexRuns(pageList, simplexPages);
        if (runs.All(run => run.Duplex))
        {
            // 全段都是双面（= 没有单面页，或单面页只落在范围外）⇒ 保持老口径的一条计划。
            return new List<FilePlan> { new(label, pageList, true, secondRotate, cm) };
        }

        return runs.Select(run => new FilePlan(label, run.Pages, run.Duplex, secondRotate, cm)).ToList();
    }

    /// <summary>这批页在纸叠里占几张纸（含单面页独张、双面段尾落单的那张）。</summary>
    public static int CountSheets(IEnumerable<int>? pages, IEnumerable<int>? simplexPages = null)
    {
        var count = 0;
        foreach (var run in SplitSimplexRuns(pages, simplexPages))
        {
            count += run.Duplex ? (run.Pages.Count + 1) / 2 : run.Pages.Count;
        }

        return count;
    }

    /// <summary>
    /// 计费单元 → (双面张数, 单面张数)。
    /// 双面段每 2 页 = 1 张双面纸，尾部落单的 1 页 = 1 张单面纸；单面页每页 = 1 张单面纸。
    /// </summary>
    public static (int DuplexSheets, int SingleSheets) ChargeUnits(
        IEnumerable<int>? pages,
        IEnumerable<int>? simplexPages = null)
    {
        var duplexSheets = 0;
        var singleSheets = 0;
        foreach (var run in SplitSimplexRuns(pages, simplexPages))
        {
            if (run.Duplex)
            {
                duplexSheets += run.Pages.Count / 2;
                singleSheets += run.Pages.Count % 2;
            }
            else
            {
                singleSheets += run.Pages.Count;
            }
        }

        return (duplexSheets, singleSheets);
    }

    private static string Format(string? value) => value is null ? "None" : $"'{value}'";
}
