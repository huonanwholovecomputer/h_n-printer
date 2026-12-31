using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Hn.Station.Console;

public sealed class OptionItem
{
    public OptionItem(string value, string label)
    {
        Value = value;
        Label = label;
    }

    public string Value { get; }
    public string Label { get; }

    public override string ToString() => Label;
}

/// <summary>站点设置与能力申报：本地配置（dry_run/printer/paper/station_name/duplex/auto_start）
/// + 云端档案（name/location/owner/duplex/auto_start/max_queue）一起保存。</summary>
public sealed class StationSettingsViewModel : INotifyPropertyChanged
{
    private readonly IConsoleController _controller;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _configOk;
    private bool _closed;
    private bool _busy;
    private bool _dryRun;
    private string _selectedPrinter = "";
    private string _selectedPaperRaw = "A4";
    private string _selectedDuplex = "none";
    private bool _autoStart = true;
    private string _stationName = "";
    private string _ownerName = "";
    private string _location = "";
    private string _maxQueueText = "20";
    private string _feedbackMessage = "";
    private string _feedbackTone = "info";
    private string _savedMessage = "";

    public StationSettingsViewModel(IConsoleController controller, StationCloudState? cloud = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        var config = controller.Config;
        if (config is null)
        {
            try
            {
                config = StationConfig.Load(controller.ConfigPath);
                _configOk = true;
            }
            catch (Exception ex)
            {
                _configOk = false;
                SetFeedback("读取配置失败：" + ex.Message, "error");
            }
        }
        else
        {
            _configOk = true;
        }

        var cloudOk = cloud is { Success: true };
        var liveCloud = cloudOk ? cloud! : new StationCloudState();
        _dryRun = config?.DryRun ?? true;

        Printers = new ObservableCollection<string>(controller.ListWindowsPrinters() ?? Array.Empty<string>());
        var configuredPrinter = (config?.PrinterName ?? "").Trim();
        if (configuredPrinter.Length > 0 && !Printers.Contains(configuredPrinter))
        {
            Printers.Insert(0, configuredPrinter);
        }
        _selectedPrinter = configuredPrinter;

        PaperChoices = new[]
        {
            new OptionItem("A4", "A4"),
            new OptionItem("A3", "A3"),
            new OptionItem("A5", "A5"),
            new OptionItem("B5", "B5"),
            new OptionItem("LETTER", "Letter"),
            new OptionItem("LEGAL", "Legal"),
            new OptionItem("", "默认（跟随打印机）"),
        };
        var paper = (config?.Paper ?? "").Trim().ToUpperInvariant();
        _selectedPaperRaw = paper.Length == 0 ? "A4" : paper;

        DuplexChoices = new[]
        {
            new OptionItem("none", "仅单面（拒接双面单）"),
            new OptionItem("auto", "自动双面（无人值守）"),
            new OptionItem("manual", "手动双面（第 2 趟人工翻纸）"),
        };
        var duplex = "";
        if (cloudOk && liveCloud.Capabilities is not null &&
            liveCloud.Capabilities.TryGetPropertyValue("duplex", out var duplexNode))
        {
            duplex = ConsoleJson.Text(duplexNode).Trim().ToLowerInvariant();
        }
        _selectedDuplex = duplex is "auto" or "manual" ? duplex : "none";
        _autoStart = cloudOk ? liveCloud.AutoStart : true;

        _stationName = cloudOk && !string.IsNullOrWhiteSpace(liveCloud.StationName)
            ? liveCloud.StationName
            : !string.IsNullOrWhiteSpace(config?.StationName) ? config!.StationName
            : config?.StationId ?? "";
        _ownerName = cloudOk ? liveCloud.OwnerName : "";
        _location = cloudOk ? liveCloud.Location : "";
        var maxQueue = cloudOk && liveCloud.MaxQueue > 0 ? liveCloud.MaxQueue : 20;
        _maxQueueText = maxQueue.ToString(CultureInfo.InvariantCulture);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Printers { get; }
    public IReadOnlyList<OptionItem> PaperChoices { get; }
    public IReadOnlyList<OptionItem> DuplexChoices { get; }

    public string ConfigError => FeedbackTone == "error" && !_configOk ? FeedbackMessage : "";
    public bool IsConfigOk => _configOk;
    public bool IsBusy => _busy;
    public bool IsClosed => _closed;
    public bool CanSave => _configOk && !_busy && !_closed;
    public bool CanEdit => _configOk && !_busy && !_closed;
    public bool CanCancel => !_busy;
    public bool IsSaved { get; private set; }
    public string SavedMessage => _savedMessage;
    public string SaveButtonText => _busy ? "正在保存…" : "保存并同步云端";
    public string FeedbackMessage { get => _feedbackMessage; private set => Set(ref _feedbackMessage, value); }
    public string FeedbackTone { get => _feedbackTone; private set => Set(ref _feedbackTone, value); }

    public bool DryRun
    {
        get => _dryRun;
        set
        {
            if (!Set(ref _dryRun, value)) return;
            OnPropertyChanged(nameof(IsDryRun));
            OnPropertyChanged(nameof(IsRealMode));
        }
    }

    public bool IsDryRun
    {
        get => DryRun;
        set
        {
            if (value) DryRun = true;
        }
    }

    public bool IsRealMode
    {
        get => !DryRun;
        set
        {
            if (value) DryRun = false;
        }
    }

    public string SelectedPrinter { get => _selectedPrinter; set => Set(ref _selectedPrinter, value ?? ""); }
    public string SelectedPaperRaw { get => _selectedPaperRaw; set => Set(ref _selectedPaperRaw, value ?? ""); }

    public string SelectedDuplex
    {
        get => _selectedDuplex;
        set
        {
            var normalized = value is "auto" or "manual" ? value : "none";
            if (!Set(ref _selectedDuplex, normalized)) return;
            OnPropertyChanged(nameof(IsDuplexNone));
            OnPropertyChanged(nameof(IsDuplexAuto));
            OnPropertyChanged(nameof(IsDuplexManual));
        }
    }

    public bool IsDuplexNone
    {
        get => SelectedDuplex == "none";
        set
        {
            if (value) SelectedDuplex = "none";
        }
    }

    public bool IsDuplexAuto
    {
        get => SelectedDuplex == "auto";
        set
        {
            if (value) SelectedDuplex = "auto";
        }
    }

    public bool IsDuplexManual
    {
        get => SelectedDuplex == "manual";
        set
        {
            if (value) SelectedDuplex = "manual";
        }
    }

    public bool AutoStart
    {
        get => _autoStart;
        set
        {
            if (!Set(ref _autoStart, value)) return;
            OnPropertyChanged(nameof(IsAutoStartMode));
            OnPropertyChanged(nameof(IsManualStartMode));
        }
    }

    public bool IsAutoStartMode
    {
        get => AutoStart;
        set
        {
            if (value) AutoStart = true;
        }
    }

    public bool IsManualStartMode
    {
        get => !AutoStart;
        set
        {
            if (value) AutoStart = false;
        }
    }

    public string StationName { get => _stationName; set => Set(ref _stationName, value ?? ""); }
    public string OwnerName { get => _ownerName; set => Set(ref _ownerName, value ?? ""); }
    public string Location { get => _location; set => Set(ref _location, value ?? ""); }
    public string MaxQueueText { get => _maxQueueText; set => Set(ref _maxQueueText, value ?? ""); }

    public StationSettingsDraft BuildDraft() => new(
        DryRun,
        (SelectedPrinter ?? "").Trim(),
        (SelectedPaperRaw ?? "").Trim().ToUpperInvariant(),
        SelectedDuplex,
        AutoStart,
        (StationName ?? "").Trim(),
        (Location ?? "").Trim(),
        (OwnerName ?? "").Trim(),
        int.TryParse((MaxQueueText ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max)
            ? max
            : 20);

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_closed) return false;
        if (_busy)
        {
            SetFeedback("正在保存，请稍候…", "warn");
            return false;
        }
        if (!_configOk)
        {
            SetFeedback("读取配置失败，无法保存", "error");
            return false;
        }
        if (!int.TryParse((MaxQueueText ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxQueue))
        {
            SetFeedback("队列上限必须是整数（1..100）", "error");
            return false;
        }
        if (maxQueue is < 1 or > 100)
        {
            SetFeedback("队列上限必须在 1..100 之间", "error");
            return false;
        }
        var printer = (SelectedPrinter ?? "").Trim();
        if (!DryRun && printer.Length == 0)
        {
            SetFeedback("真机模式必须选择或填写 Windows 打印队列名", "error");
            return false;
        }

        _busy = true;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(SaveButtonText));
        SetFeedback("正在写入配置并同步云端档案…", "info");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try
        {
            var draft = BuildDraft();
            var result = await _controller.SaveSettingsAsync(draft, linked.Token).ConfigureAwait(true);
            if (_closed) return false;
            _busy = false;
            RaiseBusyFlags();
            if (result.Ok)
            {
                _savedMessage = string.IsNullOrWhiteSpace(result.Message) ? "站点设置已保存" : result.Message;
                IsSaved = true;
                SetFeedback(_savedMessage, "ok");
                return true;
            }

            IsSaved = false;
            SetFeedback(string.IsNullOrWhiteSpace(result.Message) ? "保存失败" : result.Message, "error");
            return false;
        }
        catch (OperationCanceledException)
        {
            _busy = false;
            RaiseBusyFlags();
            if (!_closed) SetFeedback("保存已取消", "warn");
            return false;
        }
        catch (Exception ex)
        {
            _busy = false;
            RaiseBusyFlags();
            if (!_closed) SetFeedback("保存失败：" + ex.Message, "error");
            return false;
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        OnPropertyChanged(nameof(IsClosed));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanCancel));
    }

    private void RaiseBusyFlags()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(SaveButtonText));
    }

    private void SetFeedback(string message, string tone)
    {
        FeedbackMessage = message;
        FeedbackTone = tone;
        OnPropertyChanged(nameof(ConfigError));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
