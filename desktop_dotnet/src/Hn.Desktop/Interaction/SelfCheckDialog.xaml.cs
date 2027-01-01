using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 自检窗口（对齐 Python MainWindow._on_self_check 的「自检」信息框）：只读展示
/// 外部工具 / COM 引擎 / 云端 Word 引擎规则 / 系统打印机状态，不启动 Office、不打印。
/// </summary>
public partial class SelfCheckDialog : Window
{
    public SelfCheckDialog() : this(SelfCheckProbe.Collect())
    {
    }

    public SelfCheckDialog(IReadOnlyList<SelfCheckSection> sections)
    {
        InitializeComponent();
        // 高度随内容自适应（小弹窗不放大），但不超过当前屏幕工作区；超出时由内部滚动区滚动。
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 40);
        BuildRows(sections ?? Array.Empty<SelfCheckSection>());
    }

    internal StackPanel RowsPanelForTest => RowsHost;
    internal string SummaryForTest => SummaryText.Text;

    private void BuildRows(IReadOnlyList<SelfCheckSection> sections)
    {
        RowsHost.Children.Clear();
        var available = 0;
        var unavailable = 0;
        foreach (var section in sections)
        {
            if (section.Items.Count == 0) continue;
            RowsHost.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, RowsHost.Children.Count == 0 ? 0 : 12, 0, 6),
            });
            foreach (var item in section.Items)
            {
                if (item.Available == true) available++;
                else if (item.Available == false) unavailable++;
                RowsHost.Children.Add(BuildRow(item));
            }
        }

        SummaryText.Text = $"检测结果：可用 {available} 项，不可用 {unavailable} 项";
    }

    private static Border BuildRow(SelfCheckItem item)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labelPanel.Children.Add(new TextBlock { Text = item.Label, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(item.SubLabel))
        {
            var sub = new TextBlock
            {
                Text = item.SubLabel,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 8, 0),
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "SubtleForegroundBrush");
            labelPanel.Children.Add(sub);
        }

        Grid.SetColumn(labelPanel, 0);
        grid.Children.Add(labelPanel);

        if (item.Available is bool ok)
        {
            var status = new TextBlock
            {
                Text = ok ? "可用" : "不可用",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            status.SetResourceReference(TextBlock.ForegroundProperty, ok ? "SuccessBrush" : "DangerBrush");
            Grid.SetColumn(status, 1);
            grid.Children.Add(status);

            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                var detail = new TextBlock
                {
                    Text = item.Detail,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0),
                };
                detail.SetResourceReference(TextBlock.ForegroundProperty, "SubtleForegroundBrush");
                Grid.SetColumn(detail, 2);
                grid.Children.Add(detail);
            }
        }
        else
        {
            var panel = new StackPanel();
            if (!string.IsNullOrWhiteSpace(item.Headline))
            {
                var headline = new TextBlock
                {
                    Text = item.Headline,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                };
                headline.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    item.Headline.StartsWith("允许", StringComparison.Ordinal) ? "WarningBrush" : "SuccessBrush");
                panel.Children.Add(headline);
            }

            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                var detail = new TextBlock
                {
                    Text = item.Detail,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 1, 4, 0),
                    FontSize = 12,
                };
                detail.SetResourceReference(TextBlock.ForegroundProperty, "SubtleForegroundBrush");
                panel.Children.Add(detail);
            }

            Grid.SetColumn(panel, 1);
            Grid.SetColumnSpan(panel, 2);
            grid.Children.Add(panel);
        }

        return new Border { Child = grid };
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
