namespace Hn.Desktop.Batch;

/// <summary>
/// 选项面板状态：整批双面/单面、份数、首页约定（first）、装订方向。
/// 只负责组装 <c>plan.duplex</c> 的 args，不做任何页序计算、不碰打印。
/// </summary>
public sealed class BatchOptions
{
    public const string FirstOdd = "odd";
    public const string FirstEven = "even";
    public const string BindLongEdge = "long-edge";
    public const string BindShortEdge = "short-edge";

    /// <summary>整批双面（true）或整批单面（false）。</summary>
    public bool BatchDuplex { get; set; } = true;

    /// <summary>第 1 趟打哪一面：<see cref="FirstOdd"/> / <see cref="FirstEven"/>。</summary>
    public string First { get; set; } = FirstOdd;

    /// <summary>整批份数（引擎 plan.duplex.copies）。</summary>
    public int Copies { get; set; } = 1;

    /// <summary>整批份数输入是否合法（UI TextChanged 维护；非法时阻止预演）。</summary>
    public bool CopiesInputValid { get; set; } = true;

    /// <summary>装订方向：只用于算每份文件的 secondRotate，不影响页序。</summary>
    public string Binding { get; set; } = BindLongEdge;

    /// <summary>
    /// 纸路径档案：未接入（D2），暂用默认 true（与引擎/契约默认一致）。
    /// 值经 <c>ManualDuplexPlanner.RotateSecondFor</c> 与装订方向合成每份文件的 secondRotate。
    /// </summary>
    public bool SecondRotate180 { get; set; } = true;

    /// <summary>第 2 趟是否逆序（整叠原样放回 = 逆序）。</summary>
    public bool ReverseSecond { get; set; } = true;

    public BatchOptions Clone() => (BatchOptions)MemberwiseClone();

    public string FirstDisplay => First == FirstEven ? "偶数页先打（even）" : "奇数页先打（odd）";

    public string BindingDisplay => Binding == BindShortEdge ? "短边装订（short-edge）" : "长边装订（long-edge）";
}
