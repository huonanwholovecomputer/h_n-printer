using System.Windows;

namespace Hn.Station.Console;

public partial class PauseReasonDialog : Window
{
    private bool _confirmed;

    public PauseReasonDialog()
    {
        InitializeComponent();
        ConsoleWindowIcon.Apply(this);
        Loaded += (_, _) =>
        {
            SmoothScroll.Attach(this);
            TitleBarTheme.Apply(this);
            ReasonBox.Focus();
        };
    }

    public static string? Prompt(Window owner, string title, string prompt)
    {
        var dialog = new PauseReasonDialog
        {
            Owner = owner,
            Title = title,
        };
        dialog.PromptText.Text = prompt;
        return dialog.ShowDialog() == true && dialog._confirmed
            ? (dialog.ReasonBox.Text ?? "").Trim()
            : null;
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
