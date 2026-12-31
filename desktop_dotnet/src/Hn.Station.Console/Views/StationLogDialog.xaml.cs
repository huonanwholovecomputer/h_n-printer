using System.Runtime.InteropServices;
using System.Windows;

namespace Hn.Station.Console;

public partial class StationLogDialog : Window
{
    private bool _loadedOnce;

    public StationLogDialog(IConsoleController controller)
        : this(new StationLogViewModel(controller))
    {
    }

    internal StationLogDialog(StationLogViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = ViewModel;
        ConsoleWindowIcon.Apply(this);
        SmoothScroll.Attach(this);
        SmoothScroll.Enable(LogTextBox);
        Loaded += OnLoaded;
    }

    public StationLogViewModel ViewModel { get; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TitleBarTheme.Apply(this);
        if (_loadedOnce) return;
        _loadedOnce = true;
        await ViewModel.LoadAsync();
        ScrollLogToEnd();
    }

    internal void ScrollLogToEnd()
    {
        try
        {
            LogTextBox.CaretIndex = LogTextBox.Text.Length;
            LogTextBox.ScrollToEnd();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.LoadAsync();
        ScrollLogToEnd();
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        var copy = ViewModel.CopyText;
        if (copy.Length == 0)
        {
            ViewModel.NotifyCopied();
            return;
        }
        try
        {
            Clipboard.SetText(copy);
            ViewModel.NotifyCopied();
        }
        catch (Exception ex) when (ex is COMException or ExternalException or InvalidOperationException)
        {
            ViewModel.NotifyCopyFailed(ex.Message);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e) => ViewModel.Close();
}
