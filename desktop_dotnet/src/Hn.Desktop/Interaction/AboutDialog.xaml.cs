using System.Windows;
using System.Windows.Navigation;
using Hn.Desktop.Preferences;
using Hn.Update;

namespace Hn.Desktop.Interaction;

/// <summary>「关于」窗口：沿用 Python 版关于说明的结构，版本号取产品版本唯一来源 BuildVersion.Current。</summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        ProductVersionText.Text = $"HN 本地打印工具（C# 桌面端） v{BuildVersion.Current}";
    }

    private void OnGitHubNavigate(object sender, RequestNavigateEventArgs e)
    {
        ControlledProcessLauncher.TryOpenUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
