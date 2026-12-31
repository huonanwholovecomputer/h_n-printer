namespace Hn.Core.Duplex;

/// <summary>
/// 批内一个文件的打印计划（页码范围已应用，<see cref="Pages"/> 为实际要打的 1-based 页码）。
/// <see cref="SecondRotate"/> 为 null 表示"跟 PlanPasses 的默认值走"，值为文件自己的第 2 面补偿口径。
/// </summary>
public sealed record FilePlan(
    string Label,
    IReadOnlyList<int> Pages,
    bool Duplex = true,
    bool? SecondRotate = null,
    string ColorMode = "");

/// <summary>
/// 一张纸：<see cref="SideA"/> = 先出现的那一页，<see cref="SideB"/> = 后出现的那一页（null = 该面空白）。
/// <see cref="RotateSecond"/> 表示这张纸第 2 面的内容要不要转 180°（来自所属 <see cref="FilePlan"/>）。
/// </summary>
public sealed record Sheet(
    string Label,
    int? SideA,
    int? SideB,
    bool RotateSecond = false,
    string ColorMode = "");

/// <summary>
/// 一趟里的一个槽位 = 进纸盒里被抽走的一张纸。<see cref="Page"/> 为 null 表示打一张空白占位页。
/// <see cref="SheetIndex"/> 是 0-based 的纸张序号（唯一允许 0-based 的字段之一）。
/// </summary>
public sealed record PassSlot(
    string Label,
    int? Page,
    int SheetIndex,
    bool Rotate = false,
    string ColorMode = "");

/// <summary>
/// 两趟打印计划。页码全程 1-based；<see cref="PassPageIndices"/> 是唯一一处 1-based → 0-based 的转换。
/// </summary>
public sealed class PrintPlan
{
    public PrintPlan(
        IReadOnlyList<Sheet> sheets,
        IReadOnlyList<PassSlot> firstPass,
        IReadOnlyList<PassSlot> secondPass,
        int copies = 1,
        string first = ManualDuplexPlanner.FirstOdd,
        bool reverseSecond = true,
        IReadOnlyList<string>? notes = null)
    {
        Sheets = sheets;
        FirstPass = firstPass;
        SecondPass = secondPass;
        Copies = copies;
        First = first;
        ReverseSecond = reverseSecond;
        Notes = notes is null ? new List<string>() : new List<string>(notes);
    }

    public IReadOnlyList<Sheet> Sheets { get; }

    public IReadOnlyList<PassSlot> FirstPass { get; }

    public IReadOnlyList<PassSlot> SecondPass { get; }

    public int Copies { get; }

    public string First { get; }

    public bool ReverseSecond { get; }

    public List<string> Notes { get; }

    public int SheetCount => Sheets.Count;

    public int BlankSlotsFirst => CountBlanks(FirstPass);

    public int BlankSlotsSecond => CountBlanks(SecondPass);

    /// <summary>两趟合计的物理面数（= 纸张数 × 2；每张纸两趟各走一次，不计空白是否打墨）。</summary>
    public int TotalSides => FirstPass.Count + SecondPass.Count;

    /// <summary>取第 <paramref name="which"/> 趟（1/2）的槽位；与 Python 的 pass_slots 同义（非 1 即第 2 趟）。</summary>
    public IReadOnlyList<PassSlot> PassSlots(int which) => which == 1 ? FirstPass : SecondPass;

    /// <summary>第 <paramref name="which"/> 趟的 1-based 页码序列（null = 空白页）。</summary>
    public IReadOnlyList<int?> PassPages(int which) => PassSlots(which).Select(s => s.Page).ToList();

    /// <summary>
    /// 第 <paramref name="which"/> 趟的 0-based 页序列（null = 空白占位页）。
    /// ⚠ 引擎内部页码是 1-based，渲染层要 0-based —— 转换只做在这一处，别处不得再转一次。
    /// </summary>
    public IReadOnlyList<int?> PassPageIndices(int which) =>
        PassSlots(which).Select(s => s.Page is null ? (int?)null : s.Page.Value - 1).ToList();

    /// <summary>
    /// 第 <paramref name="which"/> 趟逐面的颜色模式表（对齐 Python <c>pass_color_modes</c>）；
    /// 空串表示沿用作业默认配色；空白占位槽继承同纸颜色。
    /// </summary>
    public IReadOnlyList<string> PassColorModes(int which) =>
        PassSlots(which).Select(s => s.ColorMode ?? string.Empty).ToList();

    private static int CountBlanks(IReadOnlyList<PassSlot> slots) => slots.Count(s => s.Page is null);
}

/// <summary>
/// <see cref="ManualDuplexPlanner.SplitSimplexRuns"/> 切出来的一段：连续页 + 这一段是否双面。
/// 长度 1 的"双面段"在物理上与单面纸相同，<see cref="Duplex"/> 为 false。
/// </summary>
public sealed record SimplexRun(IReadOnlyList<int> Pages, bool Duplex);
