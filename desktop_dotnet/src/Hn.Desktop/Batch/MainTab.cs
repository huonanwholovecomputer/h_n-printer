using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Hn.Desktop.Batch;

/// <summary>
/// 主窗口的一个订单标签页：独立持有文件列表、订单号、归属成员、派送/优先级/首页附加服务、备注与冻结态。
/// 打印完成后冻结（IsFrozen=true，界面只读并显示 ）；新增标签页用新实例，互不串数据。
/// </summary>
public sealed class MainTab : INotifyPropertyChanged
{
    private string _orderNumber = "";
    private string _title = "";
    private string _ownerName = "";
    private bool _isAdminPrint;
    private string _remark = "";
    private bool _isFrozen;
    private bool _deliveryEnabled;
    private string _deliveryLocation = "1号楼北楼";
    private string _deliveryPercentText = "0";
    private string _urgency = "低";
    private bool _coverPageEnabled;
    private DateTime _firstAddedAt;
    private DateTime? _printStartedAt;

    public int TabId { get; init; }

    public ObservableCollection<FileRow> Files { get; } = new();

    /// <summary>自定义标签页名称（留空显示「标签页 N」）。</summary>
    public string Title
    {
        get => _title;
        set
        {
            var next = (value ?? "").Trim();
            if (next.Length > 30) next = next[..30];
            if (_title == next) return;
            _title = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    public string DisplayTitle => _title.Length > 0 ? _title : $"标签页 {TabId}";

    public string OrderNumber
    {
        get => _orderNumber;
        set { if (_orderNumber == value) return; _orderNumber = value ?? ""; OnPropertyChanged(); }
    }

    /// <summary>该单号是否经 /api/next_order_number 向云端预占且尚未打印（关页/退出时需放弃预占）。</summary>
    public bool IsOrderReserved { get; set; }

    public string OwnerName
    {
        get => _ownerName;
        set { if (_ownerName == value) return; _ownerName = value ?? ""; OnPropertyChanged(); }
    }

    /// <summary>归属是否仍是系统默认（本机所属人/首位成员自动填充），未被用户手动选过；用于本机所属人下发/换绑时只更新默认归属。</summary>
    public bool OwnerAutoAssigned { get; set; } = true;

    public bool IsAdminPrint
    {
        get => _isAdminPrint;
        set { if (_isAdminPrint == value) return; _isAdminPrint = value; OnPropertyChanged(); }
    }

    public string Remark
    {
        get => _remark;
        set
        {
            var clipped = value ?? "";
            if (clipped.Length > 100) clipped = clipped[..100];
            if (_remark == clipped) return;
            _remark = clipped;
            OnPropertyChanged();
        }
    }

    public bool IsFrozen
    {
        get => _isFrozen;
        set
        {
            if (_isFrozen == value) return;
            _isFrozen = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusBadge));
            OnPropertyChanged(nameof(IsEditable));
        }
    }

    public bool IsEditable => !IsFrozen;

    public string StatusBadge => IsFrozen ? "已完成": "编辑中";

    public bool DeliveryEnabled
    {
        get => _deliveryEnabled;
        set
        {
            if (_deliveryEnabled == value) return;
            _deliveryEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DeliveryControlsEnabled));
        }
    }

    public bool DeliveryControlsEnabled => DeliveryEnabled && !IsFrozen;

    public string DeliveryLocation
    {
        get => _deliveryLocation;
        set { if (_deliveryLocation == value) return; _deliveryLocation = value ?? "1号楼北楼"; OnPropertyChanged(); }
    }

    public string DeliveryPercentText
    {
        get => _deliveryPercentText;
        set { if (_deliveryPercentText == value) return; _deliveryPercentText = value ?? "0"; OnPropertyChanged(); }
    }

    public string Urgency
    {
        get => _urgency;
        set { if (_urgency == value) return; _urgency = value ?? "低"; OnPropertyChanged(); }
    }

    public bool CoverPageEnabled
    {
        get => _coverPageEnabled;
        set { if (_coverPageEnabled == value) return; _coverPageEnabled = value; OnPropertyChanged(); }
    }

    public DateTime FirstAddedAt
    {
        get => _firstAddedAt;
        set { _firstAddedAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(TimeText)); }
    }

    public DateTime? PrintStartedAt
    {
        get => _printStartedAt;
        set { _printStartedAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(TimeText)); }
    }

    public string TimeText => $"首次添加：{(FirstAddedAt == default ? "—": FirstAddedAt.ToString("yyyy-MM-dd HH:mm:ss"))}　打印发起：{(PrintStartedAt is DateTime t ? t.ToString("HH:mm:ss") : "—")}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
