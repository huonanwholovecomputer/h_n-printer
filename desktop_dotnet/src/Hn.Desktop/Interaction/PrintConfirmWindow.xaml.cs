using System.Windows;
using Hn.Desktop.ViewModels;
using Hn.Printing;

namespace Hn.Desktop.Interaction;

public partial class PrintConfirmWindow : Window
{
    public PrintConfirmWindow()
    {
        InitializeComponent();
        ModeBox.ItemsSource = new[]
        {
            new PrintModeOption("单面（逐页一张）", PrintSequenceMode.Simplex),
            new PrintModeOption("自动双面（需队列人工盖章能力）", PrintSequenceMode.AutoDuplex),
            new PrintModeOption("手动双面（第 1 趟后弹翻纸确认窗）", PrintSequenceMode.ManualDuplex),
        };
        ModeBox.SelectedIndex = 0;
        RecordOnlyRadio.Checked += (_, _) => SyncEnabled();
        RealRadio.Checked += (_, _) => SyncEnabled();
        SyncEnabled();
    }

    public PrintSafetyGate Gate { get; private set; } = new();

    public PrintSequenceMode SelectedMode => ModeBox.SelectedItem is PrintModeOption option ? option.Mode : PrintSequenceMode.Simplex;

    public sealed record PrintModeOption(string Label, PrintSequenceMode Mode);

    private void SyncEnabled()
    {
        var real = RealRadio.IsChecked == true;
        PrinterBox.IsEnabled = real;
        ConfirmCheck.IsEnabled = real;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (RealRadio.IsChecked == true)
        {
            var printer = (PrinterBox.Text ?? "").Trim();
            if (printer.Length == 0)
            {
                AppMessageBox.Show(this, "真实打印必须填写打印队列名。", "受控打印", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (ConfirmCheck.IsChecked != true)
            {
                AppMessageBox.Show(this, "真实打印前必须勾选确认（会导致实体打印机出纸）。", "受控打印", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Gate = new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printer);
        }
        else
        {
            Gate = new PrintSafetyGate(PrintExecutionBackend.RecordOnly, false, "");
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
