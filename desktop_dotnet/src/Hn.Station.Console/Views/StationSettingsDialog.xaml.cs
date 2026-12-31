using System.Windows;

namespace Hn.Station.Console;

public partial class StationSettingsDialog : Window
{
    public StationSettingsDialog(IConsoleController controller, StationCloudState? cloud = null)
        : this(new StationSettingsViewModel(controller, cloud))
    {
    }

    internal StationSettingsDialog(StationSettingsViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = ViewModel;
        ConsoleWindowIcon.Apply(this);
        SmoothScroll.Attach(this);
        Loaded += (_, _) => TitleBarTheme.Apply(this);
        Closed += (_, _) => ViewModel.Close();
    }

    public StationSettingsViewModel ViewModel { get; }

    public string? SavedMessage { get; private set; }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var ok = await ViewModel.SaveAsync();
        if (!ok) return;
        SavedMessage = ViewModel.SavedMessage;
        try
        {
            DialogResult = true;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        ViewModel.Close();
        try
        {
            DialogResult = false;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }
}
