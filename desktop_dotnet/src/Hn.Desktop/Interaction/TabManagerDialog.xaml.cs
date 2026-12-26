using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Hn.Desktop.Batch;

namespace Hn.Desktop.Interaction;

/// <summary>标签页管理窗的一行（只读展示）。</summary>
public sealed class TabManagerRow
{
    public TabManagerRow(MainTab tab, decimal amount)
    {
        Tab = tab;
        Amount = amount;
    }

    public MainTab Tab { get; }
    public decimal Amount { get; }
    public int TabId => Tab.TabId;
    public string DisplayTitle => Tab.Title.Length > 0 ? Tab.Title : $"标签页 {Tab.TabId}";
    public string OrderNumberText => Tab.OrderNumber.Length > 0 ? Tab.OrderNumber : "—";
    public string StatusText => Tab.IsFrozen ? "🔒 已完成（只读）" : Tab.Files.Count == 0 ? "✏ 编辑中（空）" : "✏ 编辑中";
    public int FileCount => Tab.Files.Count;
    public string AmountText => $"¥{Amount:0.00}";
    public string TimeText => $"建 {(Tab.FirstAddedAt == default ? "—" : Tab.FirstAddedAt.ToString("MM-dd HH:mm"))} · 打 {(Tab.PrintStartedAt is DateTime t ? t.ToString("MM-dd HH:mm") : "—")}";
}

/// <summary>
/// D-9 标签页管理窗（点标签页数字或 Ctrl+Shift+T 打开）：列出全部标签页（编号/名称/订单号/状态/文件数/金额/时间），
/// 支持切换、重命名、清理空页、删除标签页；所有修改直接作用于主窗口的同一个 MainTab 集合。
/// </summary>
public partial class TabManagerDialog : Window
{
    private readonly MainWindow _window;

    public TabManagerDialog(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        InitializeComponent();
        RefreshRows(window.ActiveTab);
    }

    private void RefreshRows(MainTab? select = null)
    {
        var rows = _window.Tabs.Select(tab => new TabManagerRow(tab, _window.TotalForTab(tab))).ToList();
        TabsGrid.ItemsSource = rows;
        var target = rows.FirstOrDefault(r => ReferenceEquals(r.Tab, select ?? _window.ActiveTab)) ?? rows.FirstOrDefault();
        TabsGrid.SelectedItem = target;
        RenameBox.Text = target?.Tab.Title ?? string.Empty;
        if (target is not null)
        {
            StatusText.Text = $"已选择标签页 {target.TabId}「{target.DisplayTitle}」；双击或点「切换到该标签页」进入编辑。";
        }
    }

    private TabManagerRow? Selected => TabsGrid.SelectedItem as TabManagerRow;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Selected is { } row)
        {
            RenameBox.Text = row.Tab.Title;
            RenameBox.SelectionLength = 0;
        }
    }

    private void OnRenameTextChanged(object sender, TextChangedEventArgs e)
    {
        // 仅作输入框；重命名在点按钮 / 回车时提交，避免每敲一个字就改模型。
    }

    private void OnRenameClick(object sender, RoutedEventArgs e) => ApplyRename();

    private void ApplyRename()
    {
        if (Selected is not { } row) return;
        _window.RenameTabForManager(row.Tab, RenameBox.Text);
        var tab = row.Tab;
        RefreshRows(tab);
        StatusText.Text = $"已重命名为「{tab.DisplayTitle}」。";
    }

    private void OnSwitchClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        _window.ActivateTab(row.Tab);
        Close();
    }

    private void OnTabsGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is { } row)
        {
            _window.ActivateTab(row.Tab);
            Close();
        }
    }

    private void OnCleanEmptyClick(object sender, RoutedEventArgs e)
    {
        var removed = _window.CleanEmptyTabsForManager();
        RefreshRows();
        StatusText.Text = removed == 0 ? "没有可清理的空标签页（至少保留一个标签页）。" : $"已清理 {removed} 个空标签页。";
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        if (_window.Tabs.Count <= 1)
        {
            StatusText.Text = "至少保留一个标签页；请先点「+」新建。";
            return;
        }

        if (row.Tab.Files.Count > 0)
        {
            var answer = MessageBox.Show(this, $"标签页「{row.DisplayTitle}」还有 {row.Tab.Files.Count} 个文件，删除将丢弃它们。确定吗？", "删除标签页", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        var removedTitle = row.DisplayTitle;
        if (_window.CloseTabForManager(row.Tab))
        {
            RefreshRows();
            StatusText.Text = $"已删除标签页「{removedTitle}」。";
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
