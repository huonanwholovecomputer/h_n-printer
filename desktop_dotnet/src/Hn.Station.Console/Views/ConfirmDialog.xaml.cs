using System.Windows;

namespace Hn.Station.Console;

public partial class ConfirmDialog : Window
{
    private bool _confirmed;

    public ConfirmDialog()
    {
        InitializeComponent();
        ConsoleWindowIcon.Apply(this);
        Loaded += (_, _) =>
        {
            SmoothScroll.Attach(this);
            TitleBarTheme.Apply(this);
        };
    }

    public static bool Show(Window owner, string title, string message, string confirmText, bool danger)
    {
        var dialog = new ConfirmDialog
        {
            Owner = owner,
            Title = title,
        };
        dialog.HeadingText.Text = title;
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;
        dialog.ConfirmButton.Style = (Style)dialog.FindResource(danger ? "RedButtonStyle" : "BlueButtonStyle");
        return dialog.ShowDialog() == true && dialog._confirmed;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _confirmed = false;
        DialogResult = false;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        _confirmed = true;
        DialogResult = true;
    }
}
