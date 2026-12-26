using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 移动端风格「选择页数」选择器（对齐 mobile_apps android_app/www/index.html #rangePickerModal + print.js）：
///   · 标题 + 共 N 页；快捷「全部 / 单页(奇数页) / 双页(偶数页) / 清空」；
///   · 数字格子网格逐页多选，选中格高亮；不选任何格子 = 全部页（与移动端空范围语义一致）；
///   · 确定后把选中的离散页压缩成页码范围（如 1-3,5-6,8），供主窗口「页码范围」或「封面 / 单面页」使用。
/// 不修改文件行本身，只返回 Result 字符串，由调用方写入并刷新计价/提示。
/// </summary>
public partial class PagePickerDialog : Window
{
    private readonly int _totalPages;
    private readonly SortedSet<int> _selected = new();
    private readonly List<Button> _pageButtons = new();

    /// <summary>确定后的页码范围字符串（空串 = 全部页/未单独选页）。</summary>
    public string Result { get; private set; } = "";

    public PagePickerDialog(int totalPages, string? initialRange = "", string title = "选择页数")
    {
        if (totalPages < 1) throw new ArgumentOutOfRangeException(nameof(totalPages), "页数必须为正数");
        _totalPages = totalPages;
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        TotalText.Text = $"共 {totalPages} 页";
        _selected.UnionWith(ParseSelection(initialRange, totalPages));
        BuildGrid();
        UpdateVisuals();
    }

    /// <summary>把文本范围解析为页集合（空/非法返回空集合；只保留 1..total）。</summary>
    internal static SortedSet<int> ParseSelection(string? text, int totalPages)
    {
        var result = new SortedSet<int>();
        if (string.IsNullOrWhiteSpace(text) || totalPages < 1) return result;
        try
        {
            foreach (var page in Hn.Core.Pages.PageRange.SelectedPages(text.Trim(), totalPages))
            {
                if (page >= 1 && page <= totalPages) result.Add(page);
            }
        }
        catch (ArgumentException)
        {
        }

        return result;
    }

    /// <summary>把页集合压缩为页码范围文本：1,2,3,5,6,8 → "1-3,5-6,8"；空集合 → ""。</summary>
    internal static string FormatRanges(IEnumerable<int> pages)
    {
        var ordered = pages.Where(p => p > 0).Distinct().OrderBy(p => p).ToList();
        if (ordered.Count == 0) return "";
        var parts = new List<string>();
        var start = ordered[0];
        var previous = start;
        void Flush()
        {
            if (previous == start) parts.Add(start.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else parts.Add($"{start}-{previous}");
        }

        foreach (var page in ordered.Skip(1))
        {
            if (page == previous + 1)
            {
                previous = page;
                continue;
            }

            Flush();
            start = page;
            previous = page;
        }

        Flush();
        return string.Join(",", parts);
    }

    private void BuildGrid()
    {
        for (var page = 1; page <= _totalPages; page++)
        {
            var number = page;
            var button = new Button
            {
                Content = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Tag = number,
                MinWidth = 0,
                Height = 38,
                Margin = new Thickness(3),
                Padding = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"第 {number} 页（点击选中/取消）",
            };
            button.Click += OnPageClick;
            _pageButtons.Add(button);
            PageGrid.Children.Add(button);
        }
    }

    private void OnPageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not int page) return;
        if (!_selected.Remove(page)) _selected.Add(page);
        UpdateVisuals();
    }

    private void OnAllClick(object sender, RoutedEventArgs e)
    {
        for (var page = 1; page <= _totalPages; page++) _selected.Add(page);
        UpdateVisuals();
    }

    private void OnOddClick(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        for (var page = 1; page <= _totalPages; page += 2) _selected.Add(page);
        UpdateVisuals();
    }

    private void OnEvenClick(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        for (var page = 2; page <= _totalPages; page += 2) _selected.Add(page);
        UpdateVisuals();
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        var accent = TryFindResource("AccentBrush") as Brush;
        var accentForeground = TryFindResource("AccentForegroundBrush") as Brush;
        var normalBackground = TryFindResource("ButtonBackgroundBrush") as Brush;
        var normalForeground = TryFindResource("ForegroundBrush") as Brush;
        foreach (var button in _pageButtons)
        {
            var selected = button.Tag is int page && _selected.Contains(page);
            button.Background = selected ? accent : normalBackground;
            button.Foreground = selected ? accentForeground : normalForeground;
            button.FontWeight = selected ? FontWeights.Bold : FontWeights.Normal;
        }

        var allActive = _selected.Count == _totalPages && _totalPages > 0;
        var oddActive = _selected.Count > 0 && _selected.Count == (_totalPages + 1) / 2 && _selected.All(p => p % 2 == 1);
        var evenActive = _selected.Count > 0 && _selected.Count == _totalPages / 2 && _selected.All(p => p % 2 == 0);
        SetQuickState(AllButton, allActive, accent, accentForeground, normalBackground, normalForeground);
        SetQuickState(OddButton, oddActive, accent, accentForeground, normalBackground, normalForeground);
        SetQuickState(EvenButton, evenActive, accent, accentForeground, normalBackground, normalForeground);
        var summary = _selected.Count == 0 ? "全部页" : FormatRanges(_selected);
        SelectionSummaryText.Text = _selected.Count == 0
            ? $"未选择任何页：按全部页打印（共 {_totalPages} 页）。"
            : $"已选 {_selected.Count} 页：{Shorten(summary, 160)}";
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static void SetQuickState(Button button, bool active, Brush? accent, Brush? accentForeground, Brush? normalBackground, Brush? normalForeground)
    {
        button.Background = active ? accent : normalBackground;
        button.Foreground = active ? accentForeground : normalForeground;
        button.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        Result = _selected.Count == 0 ? "" : FormatRanges(_selected);
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
