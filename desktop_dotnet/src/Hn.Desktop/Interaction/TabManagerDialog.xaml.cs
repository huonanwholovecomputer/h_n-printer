using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Hn.Desktop.Batch;

namespace Hn.Desktop.Interaction;

/// <summary>标签页管理窗的一行（对齐 Python _show_tab_manager 6 列）。</summary>
public sealed class TabManagerRow
{
    public TabManagerRow(MainTab tab, decimal amount, bool isActive, bool hasCloud)
    {
        Tab = tab;
        Amount = amount;
        IsActive = isActive;
        HasCloud = hasCloud;
    }

    public MainTab Tab { get; }
    public decimal Amount { get; }
    public bool IsActive { get; }
    public bool HasCloud { get; }
    public int TabId => Tab.TabId;
    public string LabelText
    {
        get
        {
            var marker = IsActive ? " ★": string.Empty;
            if (Tab.IsFrozen) marker += "";
            return $"标签 {Tab.TabId}{marker}";
        }
    }
    public int FileCount => Tab.Files.Count;
    public int TotalPages => Tab.Files.Sum(f => (f.PageCount ?? 0) * (f.Copies ?? 1));
    public string AmountText => $"¥{Amount:0.00}";
    public string SourceText => HasCloud ? "云端": (FileCount > 0 ? "本地": "空");
    public string OrderNumberText => FileCount == 0 ? "--": (Tab.OrderNumber.Length > 0 ? Tab.OrderNumber : "未分配");
}

/// <summary>
/// 标签页管理窗（对齐 Python _show_tab_manager）：列出全部标签页（标签/文件数/总页数/合计费用/来源/订单号），
/// 支持双击切换、右键删除、新建、删除空标签页、删除所有已完成订单、清空全部标签页。
/// </summary>
public partial class TabManagerDialog : Window
{
    private readonly MainWindow _window;

    public TabManagerDialog(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        InitializeComponent();
        RefreshRows();
    }

    private void RefreshRows()
    {
        var active = _window.ActiveTab;
        var rows = _window.Tabs
            .Select(tab => new TabManagerRow(
                tab,
                _window.TotalForTab(tab),
                ReferenceEquals(tab, active),
                _window.IsTabFromCloud(tab)))
            .ToList();
        TabsGrid.ItemsSource = rows;
        TabsGrid.SelectedItem = null;
        DeleteFrozenButton.IsEnabled = _window.Tabs.Any(t => t.IsFrozen);
    }

    private TabManagerRow? Selected => TabsGrid.SelectedItem as TabManagerRow;

    private void OnTabsGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is not { } row) return;
        if (!ReferenceEquals(row.Tab, _window.ActiveTab))
        {
            _window.ActivateTab(row.Tab);
        }
        Close();
    }

    private void OnTabsGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }
        if (dep is DataGridRow gridRow && gridRow.Item is TabManagerRow row)
        {
            TabsGrid.SelectedItem = row;
            CtxDeleteTab.Header = $"删除标签页 {row.TabId}";
            CtxDeleteTab.Visibility = Visibility.Visible;
        }
        else
        {
            e.Handled = true;
        }
    }

    private void OnCtxDeleteTabClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        if (_window.Tabs.Count <= 1)
        {
            AppMessageBox.Show(this, "至少保留一个标签页。", "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (row.Tab.Files.Count > 0)
        {
            var answer = AppMessageBox.Show(
                this,
                $"标签页 {row.TabId} 中有 {row.Tab.Files.Count} 个文件，删除后无法恢复。\n确定删除吗？",
                "确认删除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }
        _window.CloseTabForManager(row.Tab);
        RefreshRows();
    }

    private void OnNewTabClick(object sender, RoutedEventArgs e)
    {
        _window.CreateAndActivateTab();
        RefreshRows();
    }

    private void OnCleanEmptyClick(object sender, RoutedEventArgs e)
    {
        _window.CleanEmptyTabsForManager();
        RefreshRows();
    }

    private void OnDeleteFrozenClick(object sender, RoutedEventArgs e)
    {
        var frozenCount = _window.Tabs.Count(t => t.IsFrozen);
        if (frozenCount == 0)
        {
            AppMessageBox.Show(this, "没有已完成的订单。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = AppMessageBox.Show(
            this,
            $"将删除 {frozenCount} 个已完成订单的标签页，删除后无法恢复。\n确定删除吗？",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _window.DeleteFrozenTabsForManager();
        RefreshRows();
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        var totalFiles = _window.Tabs.Sum(t => t.Files.Count);
        if (totalFiles > 0)
        {
            var answer = AppMessageBox.Show(
                this,
                $"将删除全部 {_window.Tabs.Count} 个标签页（共 {totalFiles} 个文件），重置为单个空标签页。\n\n确定清空吗？",
                "确认清空全部",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }
        _window.ClearAllTabsForManager();
        RefreshRows();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
