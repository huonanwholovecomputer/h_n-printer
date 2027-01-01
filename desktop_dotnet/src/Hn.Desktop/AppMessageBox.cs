using System.Windows;
using Hn.Desktop.Interaction;

namespace Hn.Desktop;

/// <summary>
/// 桌面端统一消息框入口：替换所有原生 MessageBox.Show，统一走主题化的 AppMessageDialog。
/// 方法签名与用法对齐 System.Windows.MessageBox（当前用到的重载：确定、确定/取消、是/否 + 默认按钮）。
/// </summary>
public static class AppMessageBox
{
    public static MessageBoxResult Show(
        Window? owner,
        string messageBoxText,
        string caption,
        MessageBoxButton button,
        MessageBoxImage icon) =>
        Show(owner, messageBoxText, caption, button, icon, MessageBoxResult.None);

    public static MessageBoxResult Show(
        Window? owner,
        string messageBoxText,
        string caption,
        MessageBoxButton button,
        MessageBoxImage icon,
        MessageBoxResult defaultResult)
    {
        var dialog = new AppMessageDialog(messageBoxText, caption, button, icon, defaultResult);
        if (owner is not null && owner.IsLoaded && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.ShowDialog();
        return dialog.Result;
    }
}
