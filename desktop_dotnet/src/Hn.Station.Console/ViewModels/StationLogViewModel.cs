using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace Hn.Station.Console;

/// <summary>日志查看（最近 150 行，只读等宽；刷新/复制全部；关闭取消后台读取）。</summary>
public sealed class StationLogViewModel : INotifyPropertyChanged
{
    public const string EmptyText = "暂无日志。";
    public const int MaxLines = 150;

    private readonly IConsoleController _controller;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;
    private bool _busy;
    private string _logText = "";
    private int _lineCount;
    private string _feedbackMessage = "";
    private string _feedbackTone = "muted";
    private string _lastLoadError = "";

    public StationLogViewModel(IConsoleController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        var logsDir = controller.Config?.LogsDir ?? "";
        LogPathText = string.IsNullOrWhiteSpace(logsDir)
            ? "station.log"
            : Path.Combine(logsDir, "station.log");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string LogPathText { get; }
    public bool IsBusy => _busy;
    public bool CanRefresh => !_busy && !_closed;
    public bool CanCopy => !_busy && !_closed && _lineCount > 0;
    public bool IsClosed => _closed;
    public int LineCount => _lineCount;
    public string LogText { get => _logText; private set => Set(ref _logText, value); }
    public string FeedbackMessage { get => _feedbackMessage; private set => Set(ref _feedbackMessage, value); }
    public string FeedbackTone { get => _feedbackTone; private set => Set(ref _feedbackTone, value); }
    public string LastLoadError => _lastLoadError;

    public string CopyText => _lineCount == 0 ? "" : LogText;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_closed) return;
        if (_busy)
        {
            SetFeedback("正在读取日志，请稍候…", "warn");
            return;
        }

        _busy = true;
        RaiseBusy();
        SetFeedback("正在读取日志…", "info");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try
        {
            var lines = await Task.Run(() => _controller.ReadRecentLogs(MaxLines), linked.Token).ConfigureAwait(true);
            if (_closed) return;
            var clean = (lines ?? Array.Empty<string>())
                .Select(line => (line ?? "").TrimEnd('\r'))
                .ToList();
            _lineCount = clean.Count;
            _lastLoadError = "";
            LogText = clean.Count == 0 ? EmptyText : string.Join(Environment.NewLine, clean);
            _busy = false;
            RaiseBusy();
            SetFeedback(clean.Count == 0 ? "暂无日志" : $"已加载最近 {clean.Count} 行", clean.Count == 0 ? "muted" : "ok");
        }
        catch (OperationCanceledException)
        {
            _busy = false;
            RaiseBusy();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _busy = false;
            _lineCount = 0;
            _lastLoadError = ex.Message;
            LogText = EmptyText;
            RaiseBusy();
            SetFeedback("读取日志失败：" + ex.Message, "error");
        }
    }

    public void NotifyCopied()
    {
        if (_closed) return;
        SetFeedback(_lineCount > 0 ? $"已复制全部日志（{_lineCount} 行）" : "当前没有可复制的日志", _lineCount > 0 ? "ok" : "warn");
    }

    public void NotifyCopyFailed(string reason)
    {
        if (_closed) return;
        SetFeedback("复制失败：" + (string.IsNullOrWhiteSpace(reason) ? "剪贴板不可用" : reason), "error");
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
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanCopy));
    }

    private void RaiseBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanCopy));
    }

    private void SetFeedback(string message, string tone)
    {
        FeedbackMessage = message;
        FeedbackTone = tone;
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
