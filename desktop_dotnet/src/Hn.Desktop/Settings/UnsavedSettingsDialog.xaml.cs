using System.Windows;

namespace Hn.Desktop.Settings;

public enum SettingsUnsavedChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>设置窗有未保存修改时关闭/取消的确认框（保存并关闭 / 不保存 / 取消），对齐 Python _confirm_close。</summary>
public partial class UnsavedSettingsDialog : Window
{
    public SettingsUnsavedChoice Choice { get; private set; } = SettingsUnsavedChoice.Cancel;

    public UnsavedSettingsDialog(IReadOnlyList<string> dirtyPages)
    {
        InitializeComponent();
        var pages = dirtyPages ?? Array.Empty<string>();
        MessageText.Text = $"还有 {pages.Count} 页设置没保存：{string.Join("、", pages)}";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        Choice = SettingsUnsavedChoice.Save;
        DialogResult = true;
    }

    private void OnDiscardClick(object sender, RoutedEventArgs e)
    {
        Choice = SettingsUnsavedChoice.Discard;
        DialogResult = false;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Choice = SettingsUnsavedChoice.Cancel;
        DialogResult = false;
    }
}
