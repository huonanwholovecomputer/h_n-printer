using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 统一的自绘消息/确认框：替代 Windows 原生 MessageBox，浅色/深色主题、字体与按钮样式跟随应用。
/// 支持「确定」「确定/取消」「确定(是)/取消(否)」三种组合，长文本在消息区滚动、按钮区始终可见。
/// </summary>
public partial class AppMessageDialog : Window
{
    private readonly MessageBoxResult _confirmResult;
    private readonly MessageBoxResult _cancelResult;
    private readonly Button _defaultButton;

    /// <summary>对话框结果：点 X / Alt+F4 未明确选择时返回安全默认值。</summary>
    public MessageBoxResult Result { get; private set; }

    public AppMessageDialog(
        string message,
        string caption,
        MessageBoxButton button,
        MessageBoxImage icon,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();

        var title = string.IsNullOrWhiteSpace(caption) ? "提示" : caption.Trim();
        Title = title;
        HeadingText.Text = title;
        MessageText.Text = message ?? string.Empty;

        var yesNo = button == MessageBoxButton.YesNo;
        _confirmResult = yesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
        _cancelResult = yesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;

        var needsCancel = button != MessageBoxButton.OK;
        CancelButton.Visibility = needsCancel ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.Margin = needsCancel ? new Thickness(0, 0, 8, 0) : new Thickness(0);

        MessageBoxResult safeDefault;
        if (!needsCancel)
        {
            safeDefault = MessageBoxResult.OK;
        }
        else if (yesNo)
        {
            safeDefault = defaultResult == MessageBoxResult.No ? MessageBoxResult.No : MessageBoxResult.Yes;
        }
        else
        {
            safeDefault = defaultResult == MessageBoxResult.Cancel ? MessageBoxResult.Cancel : MessageBoxResult.OK;
        }

        Result = safeDefault;
        _defaultButton = needsCancel && safeDefault == _cancelResult ? CancelButton : ConfirmButton;

        if (ReferenceEquals(_defaultButton, ConfirmButton))
        {
            ConfirmButton.IsDefault = true;
            if (needsCancel) CancelButton.IsCancel = true;
            else ConfirmButton.IsCancel = true;
        }
        else
        {
            CancelButton.IsDefault = true;
            CancelButton.IsCancel = true;
        }

        ApplyIcon(icon);
        Loaded += (_, _) => _defaultButton.Focus();
    }

    private void ApplyIcon(MessageBoxImage icon)
    {
        if (icon == MessageBoxImage.None)
        {
            IconBadge.Visibility = Visibility.Collapsed;
            MessageScroll.Margin = new Thickness(0, 8, 0, 0);
            return;
        }

        var (brushKey, glyph) = icon switch
        {
            MessageBoxImage.Warning => ("WarningBrush", "!"),
            MessageBoxImage.Question => ("AccentBrush", "?"),
            MessageBoxImage.Error or MessageBoxImage.Stop or MessageBoxImage.Hand => ("DangerBrush", "×"),
            _ => ("AccentBrush", "i"),
        };
        IconGlyph.Text = glyph;
        IconCircle.SetResourceReference(Shape.StrokeProperty, brushKey);
        IconGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => CloseWithResult(_confirmResult);

    private void OnCancelClick(object sender, RoutedEventArgs e) => CloseWithResult(_cancelResult);

    private void CloseWithResult(MessageBoxResult result)
    {
        Result = result;
        try
        {
            DialogResult = result == _confirmResult;
        }
        catch (InvalidOperationException)
        {
            // 非模态宿主（测试）：没有 DialogResult，直接关闭。
            Close();
        }
    }
}
