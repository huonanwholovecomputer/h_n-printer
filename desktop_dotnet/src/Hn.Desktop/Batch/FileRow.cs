using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PageRangeCore = Hn.Core.Pages.PageRange;

namespace Hn.Desktop.Batch;

/// <summary>
/// 文件列表的一行（纯 UI 状态，不解析 PDF、不读文件内容）。
///
/// 诚实口径：
///   · 页数没有真实来源（PDF 解析未接入，D2）——「页数」列显式标「未接入（D2）」，
///     另给一个**手填**输入框作为 D2 之前的临时页数来源，真实页数永远不假装；
///   · 页码范围只做语法/越界提示，行内标红，不弹窗阻塞；
///   · 整批/逐行的真正页序一律由引擎 <c>plan.duplex</c> 算，本类不参与。
/// </summary>
public sealed class FileRow : INotifyPropertyChanged
{
    private static readonly Regex RangeTokenPattern = new(@"^[0-9]+(?:-[0-9]+)?$", RegexOptions.Compiled);

    private string _pageCountText = string.Empty;
    private string _copiesText = "1";
    private string _pageRange = string.Empty;
    private bool _firstPageSimplex;

    public FileRow(string path)
    {
        Path = path ?? string.Empty;
        Label = string.IsNullOrWhiteSpace(Path) ? "(未命名)" : System.IO.Path.GetFileName(Path);
        Revalidate();
    }

    /// <summary>完整路径（只用于显示/去重，不读取文件内容）。</summary>
    public string Path { get; }

    /// <summary>文件名（列表标签）。</summary>
    public string Label { get; }

    /// <summary>页数的真实来源：未接入（D2）。</summary>
    public string PageCountSource => "未接入（D2）";

    public bool IsPdf => Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public string FormatNote => IsPdf ? "PDF（未解析，D2）" : "非 PDF（本轮只列示）";

    /// <summary>手填页数（D2 之前唯一可用的页数来源；不是解析结果，不是默认假数据）。</summary>
    public string PageCountText
    {
        get => _pageCountText;
        set
        {
            if (SetField(ref _pageCountText, value))
            {
                Revalidate();
            }
        }
    }

    /// <summary>手填页数解析结果；空/非法为 null。</summary>
    public int? PageCount => TryParsePageCount(PageCountText, out var value) ? value : null;

    /// <summary>本行份数输入（引擎 plan.duplex 没有逐文件 copies，组装时按重复 FileSpec 送达）。</summary>
    public string CopiesText
    {
        get => _copiesText;
        set
        {
            if (SetField(ref _copiesText, value))
            {
                Revalidate();
            }
        }
    }

    public int? Copies => TryParseRangeValue(CopiesText, 1, 1000) is var copies && copies > 0 ? copies : null;

    /// <summary>页码范围输入（如 1-3,5；留空 = 全部）。</summary>
    public string PageRange
    {
        get => _pageRange;
        set
        {
            if (SetField(ref _pageRange, value))
            {
                Revalidate();
            }
        }
    }

    /// <summary>「首页单面」：该文件走 plan.duplex 的 fromPages 入口，simplexPages = [1]。</summary>
    public bool FirstPageSimplex
    {
        get => _firstPageSimplex;
        set
        {
            if (SetField(ref _firstPageSimplex, value))
            {
                OnPropertyChanged(nameof(FirstPageSimplexHint));
            }
        }
    }

    public string FirstPageSimplexHint => FirstPageSimplex ? "走 fromPages（simplexPages=[1]）" : string.Empty;

    /// <summary>行内校验错误（会标红；阻止预演）。</summary>
    public string? RangeError { get; private set; }

    /// <summary>行内提醒（不阻止预演；越界/口径提示）。</summary>
    public string? RangeWarning { get; private set; }

    public string? CopiesError { get; private set; }

    public bool HasRangeError => !string.IsNullOrEmpty(RangeError);

    public bool HasRangeWarning => !string.IsNullOrEmpty(RangeWarning);

    public bool HasCopiesError => !string.IsNullOrEmpty(CopiesError);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Revalidate()
    {
        string? rangeError = null;
        string? rangeWarning = null;
        string? copiesError = null;

        if (PageCountText.Trim().Length > 0 && !TryParsePageCount(PageCountText, out _))
        {
            rangeError = "页数需为 1–1000000 的整数（PDF 解析未接入，本轮请手填）。";
        }
        else if (PageCountText.Trim().Length == 0)
        {
            rangeWarning = "页数未填：预演前请在「页数」列手填（PDF 解析未接入，D2）。";
        }

        var normalized = PageRangeCore.Normalize(PageRange);
        if (normalized.Length > 0 && rangeError is null)
        {
            var bad = new List<string>();
            foreach (var part in normalized.Split(','))
            {
                if (part.Length == 0)
                {
                    bad.Add("空片段");
                    continue;
                }

                if (!RangeTokenPattern.IsMatch(part))
                {
                    bad.Add(part);
                    continue;
                }

                var dash = part.IndexOf('-');
                if (dash < 0)
                {
                    if (TryParseRangeValue(part, 1, int.MaxValue) <= 0)
                    {
                        bad.Add(part);
                    }

                    continue;
                }

                var startText = part[..dash];
                var endText = part[(dash + 1)..];
                var start = TryParseRangeValue(startText, 1, int.MaxValue);
                var end = TryParseRangeValue(endText, 1, int.MaxValue);
                if (start <= 0 || end <= 0)
                {
                    bad.Add(part);
                }
                else if (end < start && startText.Length <= 1)
                {
                    // 与 Core/PageRange 一致：单字符倒序区间直接忽略 ⇒ 视为非法输入提示。
                    bad.Add(part);
                }
                else if (end < start)
                {
                    // 多字符倒序区间：Core 做智能拆分（"23-4" → 2,3,4），只提醒不拦。
                    rangeWarning ??= "倒序区间按现有口径做智能拆分（如 23-4）；请确认这是你要的页。";
                }
            }

            if (bad.Count > 0)
            {
                rangeError = $"页码范围格式非法：{string.Join("、", bad)}（示例：1-3,5；留空 = 全部）。";
            }
            else if (PageCount is int pageCount)
            {
                var pages = PageRangeCore.Parse(normalized, pageCount);
                if (pages.Count == 0)
                {
                    rangeWarning = "范围没有命中有效页：按现有口径会回落为全部页，请核对页数（手填）。";
                }
            }
        }

        if (CopiesText.Trim().Length == 0)
        {
            copiesError = "份数不能为空（1–1000）。";
        }
        else if (TryParseRangeValue(CopiesText, 1, 1000) <= 0)
        {
            copiesError = "份数需为 1–1000 的整数。";
        }

        RangeError = rangeError;
        RangeWarning = rangeWarning;
        CopiesError = copiesError;

        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(Copies));
        OnPropertyChanged(nameof(RangeError));
        OnPropertyChanged(nameof(RangeWarning));
        OnPropertyChanged(nameof(CopiesError));
        OnPropertyChanged(nameof(HasRangeError));
        OnPropertyChanged(nameof(HasRangeWarning));
        OnPropertyChanged(nameof(HasCopiesError));
    }

    private static bool TryParsePageCount(string? text, out int value)
    {
        value = 0;
        if (!int.TryParse((text ?? string.Empty).Trim(), out var parsed))
        {
            return false;
        }

        if (parsed is < 1 or > 1_000_000)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>正整数解析（不做范围裁剪）；非法返回 0。</summary>
    private static int TryParseRangeValue(string? text, int min, int max)
    {
        if (!int.TryParse((text ?? string.Empty).Trim(), out var parsed))
        {
            return 0;
        }

        return parsed >= min && parsed <= max ? parsed : 0;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
