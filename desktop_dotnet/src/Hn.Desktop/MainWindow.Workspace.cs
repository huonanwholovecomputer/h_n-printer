using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Hn.Cloud;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using CorePageRange = Hn.Core.Pages.PageRange;

namespace Hn.Desktop;

/// <summary>
/// 主窗口营业骨架（P0-1~P0-7）：
///   · 两行顶栏（打印机/单价/DPI + 标签页/派送/优先级/首页）；
///   · 多订单标签页、8 列计费表、订单汇总/复制栏、完整参数面板与可拖拽备注；
///   · 进度条、底部按钮栏、可拖拽日志与云端状态栏。
/// 费用一律走 Hn.Core.Pricing.PrintPriceCalculator；本文件只做界面编排，不改页序计算口径。
/// </summary>
public partial class MainWindow
{
    private const string DefaultPrinterLabel = "（系统默认打印机）";

    /// <summary>诊断渲染 Show 窗口时跳过 Loaded 的托盘/Agent 启动副作用。</summary>
    internal bool SuppressLoadedSideEffects { get; set; }

    private bool _inRefreshTotals;
    private string _priceDetailSnapshot = string.Empty;
    private decimal _coverPagePrice = 0.10m;
    private bool _suppressConvertedCopyPrompt;
    private bool _syncingScalePanel;
    private bool _scaleRowUsable;
    private DateTime _prevOrderWatchDeadline;
    private double _prevOrderEstimateSeconds;
    private string _prevOrderLabel = "";
    private readonly Dictionary<string, decimal> _urgencyPrices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, decimal> _deliveryPercentages = new(StringComparer.Ordinal);
    private string _defaultDeliveryLocation = "1号楼北楼";
    private bool _loadingDeliveryOptions;

    private void InitializeWorkspace()
    {
        LogList.ItemsSource = Logs;
        LoadDeliveryOptionsFromConfig();
        foreach (var box in new[] { SheetPaperBox, SheetOrientationBox, SheetFitBox, SheetPrintRangeBox,
                                    RowDuplexCombo, RowDuplexModeCombo, RowEngineCombo, RowDpiCombo,
                                    RowImageOrientationCombo, PanelScaleModeBox })
        {
            if (box is not null && box.SelectedIndex < 0 && box.Items.Count > 0) box.SelectedIndex = 0;
        }

        var first = AddTabModel();
        AttachTab(first);
        LoadPrinters();
        _syncingTabUi = true;
        try
        {
            if (DeliveryBox.Items.Count > 0) DeliveryBox.SelectedIndex = 0;
            if (DeliveryLocationBox.Items.Count > 0) DeliveryLocationBox.SelectedIndex = 0;
            if (UrgencyBox.Items.Count > 0) UrgencyBox.SelectedIndex = 0;
            if (CoverPageBox.Items.Count > 0) CoverPageBox.SelectedIndex = 0;
            if (OwnerCombo.Items.Count > 0) OwnerCombo.SelectedIndex = 0;
        }
        finally
        {
            _syncingTabUi = false;
        }

        PrintProgressBar.Value = 0;
        UpdateGlobalDpiFromCombo();
        UpdateCloudBadge();
        UpdateDuplexComboLabel(IsManualDuplexPrinter());
        _suppressConvertedCopyPrompt = true;
        try
        {
            SaveConvertedCopyCombo.SelectedIndex = PrintConfigStore.Read(AppPaths.PrintConfigPath).Root["keep_temp_pdf"] is JsonValue keep && keep.TryGetValue<bool>(out var keepOn) && keepOn ? 1 : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            SaveConvertedCopyCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressConvertedCopyPrompt = false;
        }
    }

    /// <summary>D-12：是否开启「保存转换副本到桌面」——读/写 print_config.json 的 keep_temp_pdf。</summary>
    private void OnSaveConvertedCopyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConvertedCopyPrompt) return;
        var want = SaveConvertedCopyCombo.SelectedIndex == 1;
        if (want)
        {
            var answer = MessageBox.Show(
                this,
                "开启「保存转换副本到桌面」后，转换出的 PDF 会额外复制到桌面。\n\n"
                + "注意：桌面副本包含顾客文档全文，且不受本工具保留期清理保护（保留期只清理本工具缓存目录）；"
                + "请在用完后手动删除，公用电脑请勿开启。\n\n确定要开启吗？",
                "确认开启「保存转换副本到桌面」",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                _suppressConvertedCopyPrompt = true;
                SaveConvertedCopyCombo.SelectedIndex = 0;
                _suppressConvertedCopyPrompt = false;
                StatusBlock.Text = "已取消开启「保存转换副本到桌面」。";
                return;
            }
        }

        try
        {
            var document = PrintConfigStore.Read(AppPaths.PrintConfigPath);
            document.Root["keep_temp_pdf"] = JsonValue.Create(want);
            PrintConfigStore.Save(AppPaths.PrintConfigPath, document);
            StatusBlock.Text = want ? "已开启「保存转换副本到桌面」：转换出的 PDF 会另存到桌面。": "已关闭「保存转换副本到桌面」。";
            PushLog(want ? "保留策略：已开启保存转换副本到桌面（桌面副本不受保留期清理保护）。": "保留策略：已关闭保存转换副本到桌面。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            _suppressConvertedCopyPrompt = true;
            SaveConvertedCopyCombo.SelectedIndex = want ? 0 : 1;
            _suppressConvertedCopyPrompt = false;
            StatusBlock.Text = "保存保留策略失败：" + exception.Message;
        }
    }

    /// <summary>开启「保存转换副本到桌面」时把转换结果复制到桌面（不覆盖已有同名文件）。</summary>
    private void CopyConvertedPdfToDesktop(FileRow row, string pdfPath)
    {
        if (SaveConvertedCopyCombo.SelectedIndex != 1) return;
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                PushLog("转换副本：桌面目录不可用，未复制。");
                return;
            }

            var invalid = Path.GetInvalidFileNameChars();
            var stem = new string(Path.GetFileNameWithoutExtension(row.Label).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            if (stem.Length == 0) stem = "converted";
            if (stem.Length > 80) stem = stem[..80];
            var target = Path.Combine(desktop, stem + ".pdf");
            if (File.Exists(target))
            {
                target = Path.Combine(desktop, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf");
            }

            File.Copy(pdfPath, target, overwrite: false);
            PushLog($"转换副本：已保存到桌面「{Path.GetFileName(target)}」（不受保留期清理保护）。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            PushLog("转换副本：复制到桌面失败：" + exception.Message);
        }
    }

    // ============================================================
    // 标签页模型与切换
    // ============================================================

    private MainTab AddTabModel()
    {
        var tab = new MainTab { TabId = ++_nextTabId, DeliveryLocation = _defaultDeliveryLocation };
        _tabs.Add(tab);
        return tab;
    }

    internal MainTab ActiveTab => _activeTab;

    internal decimal TotalForTab(MainTab tab)
    {
        foreach (var row in tab.Files) row.SetPrices(_simplexPrice, _duplexPrice);
        var baseTotal = tab.Files.Sum(row => row.CostValue);
        var delivery = tab.DeliveryEnabled ? DeliveryFeeFor(baseTotal, tab.DeliveryLocation) : 0m;
        return baseTotal + delivery
               + (_urgencyPrices.TryGetValue(tab.Urgency, out var urgency) ? urgency : 0m)
               + (tab.CoverPageEnabled ? _coverPagePrice : 0m);
    }

    /// <summary>派送百分比（只读展示/计费共用）：按当前地点从 print_config.delivery_percentages 取，缺失为 0。</summary>
    private decimal DeliveryPercentFor(string? location) =>
        location is not null && _deliveryPercentages.TryGetValue(location, out var pct) ? pct : 0m;

    private decimal DeliveryFeeFor(decimal baseTotal, string? location)
    {
        var pct = DeliveryPercentFor(location);
        return pct > 0m ? Math.Round(baseTotal * pct / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
    }

    /// <summary>
    /// 对齐 Python PrinterConfig：地点下拉来自 print_config.json 的 delivery_percentages（兼容旧键 delivery_locations），
    /// 默认地点取 delivery_location；缺失/损坏时使用内置默认表（1号楼北楼 0% 等）。只重建下拉，不改已选有效地点。
    /// </summary>
    private void LoadDeliveryOptionsFromConfig()
    {
        var percentages = new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["1号楼北楼"] = 0m,
            ["1号楼南楼"] = 5m,
            ["图书馆"] = 10m,
            ["教学楼E/F"] = 25m,
            ["女生宿舍"] = 10m,
        };
        var defaultLocation = "1号楼北楼";
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            if ((document.Root["delivery_percentages"] as JsonObject ?? document.Root["delivery_locations"] as JsonObject) is { Count: > 0 } configured)
            {
                var parsed = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var pair in configured)
                {
                    if (TryReadDecimal(pair.Value, out var percentValue)) parsed[pair.Key] = Math.Clamp(percentValue, 0m, 100m);
                }

                if (parsed.Count > 0) percentages = parsed;
            }

            if (document.Root["delivery_location"] is JsonValue locationValue && locationValue.TryGetValue<string>(out var configuredDefault)
                && !string.IsNullOrWhiteSpace(configuredDefault))
            {
                defaultLocation = configuredDefault.Trim();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        if (!percentages.ContainsKey(defaultLocation)) defaultLocation = percentages.Keys.FirstOrDefault() ?? "1号楼北楼";
        _deliveryPercentages.Clear();
        foreach (var pair in percentages) _deliveryPercentages[pair.Key] = pair.Value;
        _defaultDeliveryLocation = defaultLocation;
        if (DeliveryLocationBox is null) return;
        var keep = _activeTab?.DeliveryLocation;
        if (string.IsNullOrWhiteSpace(keep) || !_deliveryPercentages.ContainsKey(keep))
        {
            keep = DeliveryLocationBox.SelectedItem is ComboBoxItem old && old.Tag is string oldTag && _deliveryPercentages.ContainsKey(oldTag)
                ? oldTag
                : _defaultDeliveryLocation;
        }

        _loadingDeliveryOptions = true;
        try
        {
            DeliveryLocationBox.Items.Clear();
            foreach (var location in _deliveryPercentages.Keys)
            {
                DeliveryLocationBox.Items.Add(new ComboBoxItem { Content = location, Tag = location });
            }

            SelectComboByTag(DeliveryLocationBox, keep);
            if (_activeTab is not null) _activeTab.DeliveryLocation = keep;
        }
        finally
        {
            _loadingDeliveryOptions = false;
        }
    }

    private static bool TryReadDecimal(JsonNode? node, out decimal value)
    {
        value = 0m;
        if (node is not JsonValue json) return false;
        if (json.TryGetValue<decimal>(out var d)) { value = d; return true; }
        if (json.TryGetValue<double>(out var f) && !double.IsNaN(f) && !double.IsInfinity(f)) { value = (decimal)f; return true; }
        if (json.TryGetValue<long>(out var l)) { value = l; return true; }
        if (json.TryGetValue<int>(out var i)) { value = i; return true; }
        return false;
    }

    /// <summary>标签页管理窗调用：无确认移除一个标签页（至少保留一个）；若是活动页则切到相邻页。</summary>
    internal bool CloseTabForManager(MainTab tab)
    {
        if (_tabs.Count <= 1 || !_tabs.Contains(tab)) return false;
        var index = _tabs.IndexOf(tab);
        var wasActive = ReferenceEquals(_activeTab, tab);
        try
        {
            tab.Files.CollectionChanged -= OnActiveFilesChanged;
            tab.PropertyChanged -= OnActiveTabPropertyChanged;
        }
        catch (Exception)
        {
        }

        foreach (var row in tab.Files)
        {
            _rowCloudTasks.Remove(row);
            _convertedPreview.Remove(row);
        }

        _tabs.RemoveAt(index);
        if (wasActive)
        {
            AttachTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
        }
        else
        {
            UpdateTabChrome();
        }

        return true;
    }

    internal int CleanEmptyTabsForManager()
    {
        var removed = 0;
        foreach (var tab in _tabs.Where(t => !ReferenceEquals(t, _activeTab) && t.Files.Count == 0).ToList())
        {
            if (_tabs.Count <= 1) break;
            if (CloseTabForManager(tab)) removed++;
        }

        return removed;
    }

    internal bool IsTabFromCloud(MainTab tab) => tab.Files.Any(row => _rowCloudTasks.ContainsKey(row));

    internal int DeleteFrozenTabsForManager()
    {
        var frozen = _tabs.Where(t => t.IsFrozen).ToList();
        if (frozen.Count == 0) return 0;
        var removed = 0;
        foreach (var tab in frozen)
        {
            if (_tabs.Count <= 1)
            {
                ClearTabForReset(tab);
                removed++;
                break;
            }
            if (CloseTabForManager(tab)) removed++;
        }
        return removed;
    }

    internal void ClearAllTabsForManager()
    {
        var keep = _tabs[0];
        foreach (var tab in _tabs.Skip(1).ToList())
        {
            CloseTabForManager(tab);
        }
        ClearTabForReset(keep);
        AttachTab(keep);
        UpdateTabChrome();
        RefreshTotals();
    }

    private void ClearTabForReset(MainTab tab)
    {
        foreach (var row in tab.Files.ToList())
        {
            _rowCloudTasks.Remove(row);
            _convertedPreview.Remove(row);
        }
        tab.Files.Clear();
        tab.OrderNumber = "";
        tab.OwnerName = "";
        tab.IsAdminPrint = false;
        tab.Remark = "";
        tab.Title = "";
        tab.IsFrozen = false;
        tab.DeliveryEnabled = false;
        tab.Urgency = "低";
        tab.CoverPageEnabled = false;
        tab.FirstAddedAt = default;
        tab.PrintStartedAt = null;
    }

    internal void RenameTabForManager(MainTab tab, string title)
    {
        tab.Title = title;
        UpdateTabChrome();
    }

    private void OnTabManagerClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.TabManagerDialog(this) { Owner = this };
        dialog.ShowDialog();
        UpdateTabChrome();
        RefreshTotals();
    }

    private void OnPauseScheduleClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.PauseScheduleDialog(this) { Owner = this };
        dialog.ShowDialog();
        StatusBlock.Text = "接单状态：" + CloudOrderScheduleDescription();
    }

    private void OnOfflineOrdersClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.OfflineOrdersDialog(this) { Owner = this };
        dialog.ShowDialog();
        UpdateCloudBadge();
    }

    private void OnExternalLedgerClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.ExternalPrintDialog(this) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnDownloadCodeClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.DownloadCodeDialog(this) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnDuplexRemedyClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Hn.Desktop.Interaction.DuplexRemedyDialog(this) { Owner = this };
        dialog.ShowDialog();
        UpdateRemedyMenuBadge();
    }

    private void UpdateRemedyMenuBadge()
    {
        try
        {
            var pending = Hn.Persistence.DuplexRemedyLedger.ForConfigDirectory(SprintDataDirectory).PendingCount();
            if (RemedyMenuItem is not null)
            {
                RemedyMenuItem.Header = pending > 0 ? $"半成品补救…（{pending}）(_R)": "半成品补救…(_R)";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (RemedyMenuItem is not null) RemedyMenuItem.Header = "半成品补救…(_R)";
        }
    }

    /// <summary>新建并切换到新标签页（Ctrl+T / Ctrl+N 也走这里）。</summary>
    public MainTab CreateAndActivateTab()
    {
        var tab = AddTabModel();
        AttachTab(tab);
        PushLog($"新建标签页 {tab.TabId}。");
        return tab;
    }

    public void ActivateTab(MainTab tab)
    {
        if (!_tabs.Contains(tab)) return;
        AttachTab(tab);
    }

    private void AttachTab(MainTab tab)
    {
        if (_activeTab is not null)
        {
            try
            {
                _activeTab.Files.CollectionChanged -= OnActiveFilesChanged;
                _activeTab.PropertyChanged -= OnActiveTabPropertyChanged;
            }
            catch (Exception)
            {
            }
        }

        _activeTab = tab;
        tab.Files.CollectionChanged += OnActiveFilesChanged;
        tab.PropertyChanged += OnActiveTabPropertyChanged;
        FileList.ItemsSource = tab.Files;
        _syncingTabUi = true;
        try
        {
            OrderNumberText.Text = FormatOrderNumber(tab.OrderNumber);
            DeliveryBox.SelectedIndex = tab.DeliveryEnabled ? 1 : 0;
            SelectComboByTag(DeliveryLocationBox, tab.DeliveryLocation);
            tab.DeliveryLocation = ComboTag(DeliveryLocationBox) is { Length: > 0 } effectiveLocation ? effectiveLocation : _defaultDeliveryLocation;
            DeliveryPercentText.Text = $"{DeliveryPercentFor(tab.DeliveryLocation):0}%";
            SelectComboByTag(UrgencyBox, tab.Urgency);
            CoverPageBox.SelectedIndex = tab.CoverPageEnabled ? 1 : 0;
            AdminPrintCheck.IsChecked = tab.IsAdminPrint;
            SelectComboByTag(OwnerCombo, tab.OwnerName);
            NotesBox.Text = tab.Remark;
        }
        finally
        {
            _syncingTabUi = false;
        }

        ApplyTabEditability();
        UpdateTabChrome();
        UpdateRowSelectionUi();
        RefreshTotals();
    }

    private void ApplyTabEditability()
    {
        var editable = !_activeTab.IsFrozen;
        DeliveryBox.IsEnabled = editable;
        DeliveryLocationBox.IsEnabled = editable && _activeTab.DeliveryEnabled;
        UrgencyBox.IsEnabled = editable;
        CoverPageBox.IsEnabled = editable;
        AdminPrintCheck.IsEnabled = editable;
        OwnerCombo.IsEnabled = editable;
        NotesBox.IsEnabled = editable;
        PrintButton.IsEnabled = editable;
        EditGroup.IsEnabled = editable && FileList.SelectedItems.Count > 0;
    }

    private void UpdateTabChrome()
    {
        if (_activeTab is null) return;
        // 对齐 Python：工具条中间是固定 36px 的页号「数字」；完整标题在上一行左侧状态徽标里。
        TabSwitchButton.Content = (_tabs.IndexOf(_activeTab) + 1).ToString(CultureInfo.InvariantCulture);
        TabBadgeText.Text = _activeTab.IsFrozen ? "已锁": "";
        TabBadgeText.ToolTip = _activeTab.IsFrozen ? "已完成并冻结为只读": "正在编辑（打印完成后冻结为只读）";
        TabTimeText.Text = _activeTab.TimeText;
        TabTimeText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            _activeTab.FirstAddedAt == default ? "DisabledForegroundBrush" : "SubtleForegroundBrush");
        if (ClearTabButton is not null)
        {
            var hasOtherEmpty = _tabs.Any(t => !ReferenceEquals(t, _activeTab) && t.Files.Count == 0);
            ClearTabButton.IsEnabled = hasOtherEmpty;
            ClearTabButton.ToolTip = hasOtherEmpty ? "删除所有空标签页（不含当前）" : "没有其他空标签页可清理";
        }
        if (TabHeaderStatusText is not null) TabHeaderStatusText.Text = _activeTab.IsFrozen ? $"{_activeTab.DisplayTitle}": $"{_activeTab.DisplayTitle}";
    }

    private void OnActiveTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _activeTab))
        {
            if (e.PropertyName == nameof(MainTab.OrderNumber) && OrderNumberText is not null)
            {
                OrderNumberText.Text = FormatOrderNumber(_activeTab.OrderNumber);
            }

            UpdateTabChrome();
            if (e.PropertyName is nameof(MainTab.IsFrozen) or nameof(MainTab.DeliveryEnabled))
            {
                ApplyTabEditability();
                UpdateRowSelectionUi();
            }
        }
    }

    /// <summary>订单号只读展示（对齐 Python）：未分配显示「未分配订单号」，已有号显示「单号」。</summary>
    private static string FormatOrderNumber(string? orderNumber) =>
        string.IsNullOrWhiteSpace(orderNumber) ? "未分配订单号": $"{orderNumber.Trim()}";

    private void OnAddTabClick(object sender, RoutedEventArgs e) => CreateAndActivateTab();

    private void OnCycleTabClick(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count <= 1)
        {
            StatusBlock.Text = "只有一个标签页；点「+」新建标签页。";
            return;
        }

        var index = _tabs.IndexOf(_activeTab);
        AttachTab(_tabs[(index + 1) % _tabs.Count]);
        StatusBlock.Text = $"已切换到 {_activeTab.DisplayTitle}（共 {_tabs.Count} 个标签页）。";
    }

    private void OnRemoveTabClick(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count <= 1)
        {
            StatusBlock.Text = "至少保留一个标签页；要清空当前页请点「空」。";
            return;
        }

        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "该标签页已完成并冻结，不能关闭；可新建标签页继续。";
            return;
        }

        if (_activeTab.Files.Count > 0)
        {
            var answer = MessageBox.Show(this, $"当前标签页还有 {_activeTab.Files.Count} 个文件，关闭将丢弃它们。确定关闭吗？", "关闭标签页", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        var index = _tabs.IndexOf(_activeTab);
        var closing = _activeTab;
        closing.Files.CollectionChanged -= OnActiveFilesChanged;
        closing.PropertyChanged -= OnActiveTabPropertyChanged;
        foreach (var row in closing.Files) _rowCloudTasks.Remove(row);
        _tabs.Remove(closing);
        var next = _tabs[Math.Min(index, _tabs.Count - 1)];
        AttachTab(next);
        StatusBlock.Text = $"已关闭 {closing.DisplayTitle}，当前 {next.DisplayTitle}。";
        PushLog($"关闭标签页 {closing.DisplayTitle}。");
    }

    private void OnCleanEmptyTabsClick(object sender, RoutedEventArgs e)
    {
        var removed = CleanEmptyTabsForManager();
        if (removed > 0) PushLog($"已清理 {removed} 个空标签页。");
        UpdateTabChrome();
        RefreshTotals();
    }

    private void OnClearActiveTabClick(object sender, RoutedEventArgs e) => OnClearListClick(sender, e);

    private void OnActiveFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (FileRow row in e.NewItems) row.PropertyChanged += OnFileRowPropertyChanged;
        }

        if (e.OldItems is not null)
        {
            foreach (FileRow row in e.OldItems) row.PropertyChanged -= OnFileRowPropertyChanged;
        }

        if (e.Action == NotifyCollectionChangedAction.Add && _activeTab.Files.Count == (e.NewItems?.Count ?? 0))
        {
            _activeTab.FirstAddedAt = DateTime.Now;
        }

        if (e.Action is NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Remove && _activeTab.Files.Count == 0)
        {
            ClearPreview("列表已清空：请重新添加文件并预演。");
        }

        UpdateTabChrome();
        RefreshTotals();
        UpdateRowSelectionUi();
    }

    private void OnFileRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_inRefreshTotals) return;
        if (sender is FileRow row && _activeTab is not null && _activeTab.Files.Contains(row))
        {
            if (ReferenceEquals(row, FileList.SelectedItem)
                && e.PropertyName is nameof(FileRow.AgentDuplex) or nameof(FileRow.AgentDuplexMode) or nameof(FileRow.AgentEngine) or nameof(FileRow.AgentImageOrientation))
            {
                UpdateRowSelectionUi();
            }

            RefreshTotals();
        }
    }

    private System.Windows.Threading.DispatcherTimer CreateUndoTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (_undoClearFiles is null)
            {
                timer.Stop();
                return;
            }

            var remaining = _undoClearDeadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                _undoClearFiles = null;
                _undoClearTab = null;
                ClearButton.Content = "✖ 清空列表";
                timer.Stop();
            }
            else
            {
                ClearButton.Content = $"↩ 撤销清空（{Math.Ceiling(remaining.TotalSeconds):0}s）";
            }
        };
        return timer;
    }

    // ============================================================
    // 计价、合计与复制
    // ============================================================

    private static decimal ReadDecimal(JsonObject root, string key, decimal fallback)
    {
        if (!root.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d)) return (decimal)d;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }

        return fallback;
    }

    private void LoadPricesFromConfig()
    {
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            _simplexPrice = Math.Max(0m, ReadDecimal(document.Root, "simplex_price", 0.2m));
            _duplexPrice = Math.Max(0m, ReadDecimal(document.Root, "duplex_price", 0.3m));
            _coverPagePrice = Math.Max(0m, ReadDecimal(document.Root, "cover_page_price", 0.10m));
            _urgencyPrices.Clear();
            if (document.Root["urgency_prices"] is JsonObject urgency)
            {
                foreach (var pair in urgency)
                {
                    if (pair.Value is JsonValue v && v.TryGetValue<double>(out var d)) _urgencyPrices[pair.Key] = (decimal)d;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        LoadDeliveryOptionsFromConfig();
        SyncScalePanelFromConfig();
        foreach (var row in _tabs.SelectMany(t => t.Files)) row.SetPrices(_simplexPrice, _duplexPrice);
    }

    private void RefreshTotals()
    {
        if (_inRefreshTotals || _activeTab is null) return;
        _inRefreshTotals = true;
        try
        {
            var tab = _activeTab;
            foreach (var row in _tabs.SelectMany(t => t.Files)) row.SetPrices(_simplexPrice, _duplexPrice);
            decimal total = 0m;
            var sheets = 0;
            var blanks = 0;
            var detail = new StringBuilder();
            foreach (var row in tab.Files)
            {
                total += row.CostValue;
                if (row.PageCount is not int pages || pages <= 0) continue;
                try
                {
                    var selected = CorePageRange.SelectedPages(row.PageRange, pages);
                    if (selected.Count == 0) selected = Enumerable.Range(1, pages).ToList();
        var simplex = CorePageRange.SimplexPageSet(row.PageRange, pages, row.SimplexPages);
                    var copies = row.Copies ?? 1;
                    if (row.EffectiveDuplex == "on")
                    {
                        var (pairs, remainder) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
                        sheets += (pairs + remainder) * copies;
                        if (remainder > 0) blanks += copies;
                    }
                    else
                    {
                        sheets += selected.Count * copies;
                    }
                }
                catch (ArgumentException)
                {
                }
            }

            var urgencyExtra = _urgencyPrices.TryGetValue(tab.Urgency, out var u) ? u : 0m;
            var coverExtra = tab.CoverPageEnabled ? _coverPagePrice : 0m;
            var baseTotal = total;
            var deliveryPercent = DeliveryPercentFor(tab.DeliveryLocation);
            var deliveryExtra = tab.DeliveryEnabled ? DeliveryFeeFor(baseTotal, tab.DeliveryLocation) : 0m;
            total += urgencyExtra + coverExtra + deliveryExtra;
            DeliveryPercentText.Text = $"{deliveryPercent:0}%";
            DeliveryPercentText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                tab.DeliveryEnabled && deliveryPercent > 0 ? "ForegroundBrush" : "DisabledForegroundBrush");

            PriceInfoText.Text = $"单面：{_simplexPrice:0.00} 元/张　双面：{_duplexPrice:0.00} 元/张";
            PaperSummaryText.Text = $"耗纸: {sheets}张; 预估时间: {sheets * 4 / 60}分{sheets * 4 % 60}秒";
            // 对齐 Python _print_estimate_label：没有文件时整块隐藏（否则 0 张占位把合计/复制推挤，展开复制明细会溢出）。
            PaperSummaryText.Visibility = tab.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TotalCostText.Text = $"合计：¥{total:0.00}";
            var rate = sheets > 0 ? 100.0 * blanks / sheets : 0.0;
            BlankRateText.Text = $"空白页率 {rate:0}%（{sheets} 张里 {blanks} 张背面空）";
            // 与 Python 一致：没有空白背面就整块隐藏；否则空列表也常驻一条 0%，会把「单面文件优先打印」推远。
            BlankRateText.Visibility = blanks > 0 && sheets > 0 ? Visibility.Visible : Visibility.Collapsed;
            UrgencyPriceText.Text = $"{urgencyExtra:0.00} 元";
            UrgencyPriceText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                urgencyExtra > 0 ? "ForegroundBrush" : "DisabledForegroundBrush");
            CoverPriceText.Text = $"{coverExtra:0.00} 元";
            CoverPriceText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                coverExtra > 0 ? "ForegroundBrush" : "DisabledForegroundBrush");
            DeliveryLocationBox.IsEnabled = !tab.IsFrozen && tab.DeliveryEnabled;

            detail.Append($"计费明细（{DateTime.Now:HH:mm:ss}）：页数未确认的文件不参与合计");
            foreach (var row in tab.Files)
            {
                detail.AppendLine();
                detail.Append($"· {row.Label}：{row.CostText}（{row.Copies ?? 1} 份 / {row.DuplexDisplay} / 范围 {row.RangeDisplay}）");
            }

            if (urgencyExtra > 0)
            {
                detail.AppendLine();
                detail.Append($"· 加急（{tab.Urgency}）：+¥{urgencyExtra:0.00}");
            }

            if (coverExtra > 0)
            {
                detail.AppendLine();
                detail.Append($"· 首页封面：+¥{coverExtra:0.00}");
            }

            if (deliveryExtra > 0)
            {
                detail.AppendLine();
                detail.Append($"· 派送（{tab.DeliveryLocation} {deliveryPercent:0}%）：+¥{deliveryExtra:0.00}");
            }

            detail.AppendLine();
            detail.Append($"合计：¥{total:0.00}");
            _priceDetailSnapshot = detail.ToString();
            UpdateTableColumnWidths(tab);
        }
        finally
        {
            _inRefreshTotals = false;
        }
    }

    /// <summary>
    /// 对齐 Python QHeaderView.ResizeToContents：非文件名列完全按「表头 + 所有行当前显示文本」测量并自适应加宽/缩短；
    /// 文件名列保持 * 吃掉剩余宽度；同时锁定 MinWidth ≥ 表头实测宽度且禁止手动调列宽，杜绝表头被挤窄或裁切。
    /// </summary>
    private void UpdateTableColumnWidths(MainTab tab)
    {
        if (FileList?.Columns is null || FileList.Columns.Count < 8) return;
        var family = FileList.FontFamily ?? new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        var fontSize = FileList.FontSize > 0 ? FileList.FontSize : 13.0;
        var pixelsPerDip = System.Windows.Media.VisualTreeHelper.GetDpi(FileList).PixelsPerDip;
        if (!(pixelsPerDip > 0)) pixelsPerDip = 1.0;
        var specs = new (int Index, string Header, Func<FileRow, string> Value)[]
        {
            (1, "份数", row => row.CopiesText),
            (2, "单/双面", row => row.DuplexDisplay),
            (3, "页码范围", row => row.RangeDisplay),
            (4, "页数", row => row.PageCountDisplay),
            (5, "方向", row => row.OrientationText),
            (6, "引擎", row => row.EngineText),
            (7, "费用", row => row.CostText),
        };
        // 表头与单元格左右各 Padding 8px（共 16px）+ 6px 留白，防止 DPI 取整或加粗字形边缘触发省略号。
        const double horizontalPadding = 22.0;
        double Measure(string? text, FontWeight weight)
        {
            var formatted = new System.Windows.Media.FormattedText(
                text ?? "",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
                fontSize,
                System.Windows.Media.Brushes.White,
                new System.Windows.Media.NumberSubstitution(),
                System.Windows.Media.TextFormattingMode.Display,
                pixelsPerDip);
            return formatted.WidthIncludingTrailingWhitespace;
        }

        // 文件名列也保证不低于自身表头宽度，避免极窄窗口下表头裁切。
        var fileHeaderMin = Math.Ceiling(Measure("文件名", FontWeights.Bold) + horizontalPadding);
        FileList.Columns[0].CanUserResize = false;
        FileList.Columns[0].MinWidth = Math.Max(160.0, fileHeaderMin);

        foreach (var spec in specs)
        {
            var headerWidth = Math.Ceiling(Measure(spec.Header, FontWeights.Bold) + horizontalPadding);
            var width = headerWidth;
            foreach (var row in tab.Files)
            {
                width = Math.Max(width, Math.Ceiling(Measure(spec.Value(row), FontWeights.Normal) + horizontalPadding));
            }

            var column = FileList.Columns[spec.Index];
            column.CanUserResize = false;
            if (Math.Abs(column.MinWidth - headerWidth) > 0.01)
            {
                column.MinWidth = headerWidth;
            }
            if (!column.Width.IsAbsolute || Math.Abs(column.Width.Value - width) > 0.01)
            {
                column.Width = new System.Windows.Controls.DataGridLength(width);
            }
        }
    }

    private void OnCopyPriceClick(object sender, RoutedEventArgs e)
    {
        var blocked = PriceCopyBlockMessage("复制价格", _activeTab.Files);
        if (blocked.Length > 0)
        {
            StatusBlock.Text = blocked;
            PushLog("复制价格被拦截：" + blocked);
            MessageBox.Show(this, blocked, "复制价格", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var total = _activeTab.Files.Sum(r => r.CostValue)
                    + (_urgencyPrices.TryGetValue(_activeTab.Urgency, out var u) ? u : 0m)
                    + (_activeTab.CoverPageEnabled ? _coverPagePrice : 0m);
        try
        {
            Clipboard.SetText(total.ToString("0.00", CultureInfo.InvariantCulture));
            StatusBlock.Text = $"已复制合计金额：¥{total:0.00}";
            PushLog($"已复制合计：¥{total:0.00}");
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException or ExternalException)
        {
            StatusBlock.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnTogglePriceDetailClick(object sender, RoutedEventArgs e)
    {
        // 对齐 Python _on_toggle_detail：这里只展开/收起「复制计费明细」按钮，不再内联展示计费明细文本窗。
        var show = CopyDetailButton.Visibility != Visibility.Visible;
        CopyDetailButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailToggleButton.Content = show ? "⏶": "⏷";
        DetailToggleButton.ToolTip = show ? "隐藏计费明细": "展开计费明细";
        if (show) RefreshTotals();
    }

    private System.Windows.Threading.DispatcherTimer? _copyDetailFeedbackTimer;

    /// <summary>「复制计费明细」按钮：沿用 Ctrl+Shift+C 同一复制/拦截口径，成功后按钮短暂显示「已复制」并禁用 5 秒（对齐 Python）。</summary>
    private void OnCopyDetailClick(object sender, RoutedEventArgs e)
    {
        CopyPriceDetailToClipboard();
        if (!StatusBlock.Text.StartsWith("已复制计费明细", StringComparison.Ordinal)) return;
        CopyDetailButton.Content = "已复制";
        CopyDetailButton.IsEnabled = false;
        _copyDetailFeedbackTimer?.Stop();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _copyDetailFeedbackTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            CopyDetailButton.Content = "复制计费明细";
            CopyDetailButton.IsEnabled = true;
        };
        timer.Start();
    }

    // ============================================================
    // 标签页附加服务（派送 / 优先级 / 首页）与备注
    // ============================================================

    private static string ComboTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private static void SelectComboByTag(ComboBox box, string? tag)
    {
        var wanted = tag ?? "";
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string ?? "", wanted, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }

        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void OnTabComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTabUi || _loadingDeliveryOptions || _activeTab is null) return;
        _activeTab.DeliveryEnabled = DeliveryBox.SelectedIndex == 1;
        _activeTab.DeliveryLocation = ComboTag(DeliveryLocationBox) is { Length: > 0 } location ? location : _defaultDeliveryLocation;
        _activeTab.Urgency = ComboTag(UrgencyBox) is { Length: > 0 } urgency ? urgency : "低";
        _activeTab.CoverPageEnabled = CoverPageBox.SelectedIndex == 1;
        if (_activeTab.OwnerName != ComboTag(OwnerCombo))
        {
            var tag = ComboTag(OwnerCombo);
            _activeTab.OwnerName = tag;
        }

        RefreshTotals();
    }

    private void OnTabTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingTabUi || _activeTab is null) return;
        if (ReferenceEquals(sender, NotesBox))
        {
            _activeTab.Remark = NotesBox.Text ?? "";
        }
    }

    private void OnTabCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingTabUi || _activeTab is null) return;
        _activeTab.IsAdminPrint = AdminPrintCheck.IsChecked == true;
    }

    private void OnNotesChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingTabUi || _activeTab is null) return;
        _activeTab.Remark = NotesBox.Text ?? "";
    }

    // ============================================================
    // 选中行参数面板
    // ============================================================

    private List<FileRow> SelectedRows() =>
        FileList.SelectedItems is null ? new List<FileRow>() : FileList.SelectedItems.Cast<FileRow>().ToList();

    private void OnFileSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRowSelectionUi();

    private void UpdateRowSelectionUi()
    {
        if (EditGroup is null || _activeTab is null) return;
        var selected = SelectedRows();
        var editable = !_activeTab.IsFrozen;
        EditGroup.IsEnabled = editable && selected.Count > 0;
        if (selected.Count == 0)
        {
            SheetLayoutGroup.Visibility = Visibility.Collapsed;
            SimplexPagesRow.Visibility = Visibility.Collapsed;
            _syncingRowUi = true;
            try
            {
                // 未选中任务：下拉回到可见的默认展示（整组已禁用，呈灰色默认值而不是空白）。
                SelectComboByTag(RowDuplexCombo, "on");
                SelectComboByTag(RowDuplexModeCombo, "");
                SelectComboByTag(RowEngineCombo, "");
                SelectComboByTag(RowDpiCombo, "0");
                SelectComboByTag(RowImageOrientationCombo, "auto");
                SimplexEnabledCheck.IsChecked = false;
            }
            finally
            {
                _syncingRowUi = false;
            }

            UpdateScaleRowUsable(selected, editable);
            UpdateDuplexHintForSelection();
            return;
        }

        var first = selected[0];
        _syncingRowUi = true;
        try
        {
            SelectComboByTag(RowDuplexCombo, first.AgentDuplex == "on"? "on": "off");
            SelectComboByTag(RowDuplexModeCombo, first.AgentDuplexMode);
            SelectComboByTag(RowEngineCombo, first.AgentEngine);
            SelectComboByTag(RowImageOrientationCombo, string.IsNullOrEmpty(first.AgentImageOrientation) ? "auto": first.AgentImageOrientation);
            SelectComboByTag(RowDpiCombo, Math.Max(0, first.AgentDpi).ToString(CultureInfo.InvariantCulture));
            SimplexEnabledCheck.IsChecked = first.SimplexPages.Length > 0;
            SimplexPagesRow.Visibility = SimplexEnabledCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _syncingRowUi = false;
        }

        SheetLayoutGroup.Visibility = selected.Any(r => r.IsSpreadsheet) ? Visibility.Visible : Visibility.Collapsed;
        if (SheetLayoutGroup.Visibility == Visibility.Visible)
        {
            var sheet = selected.First(r => r.IsSpreadsheet);
            try
            {
                if (JsonNode.Parse(string.IsNullOrWhiteSpace(sheet.AgentXlsxOptionsJson) ? "{}": sheet.AgentXlsxOptionsJson) is JsonObject opts)
                {
                    SelectComboByTag(SheetPaperBox, opts["paper_size"]?.GetValue<string>() is { Length: > 0 } paper ? paper : "A4");
                    SelectComboByTag(SheetOrientationBox, opts["orientation"]?.GetValue<string>() ?? "");
                    SelectComboByTag(SheetFitBox, opts["fit"]?.GetValue<string>() is { Length: > 0 } fit ? fit : "none");
                    SelectComboByTag(SheetPrintRangeBox, opts["print_range"]?.GetValue<string>() is { Length: > 0 } range ? range : "active");
                    SheetCenterCheck.IsChecked = opts["center_h"]?.GetValue<bool>() == true;
                    SheetHeaderBox.Text = opts["header"]?.GetValue<string>() ?? "";
                    SheetFooterBox.Text = opts["footer"]?.GetValue<string>() ?? "";
                    SheetNameBox.Text = opts["sheet"]?.GetValue<string>() ?? "";
                }
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            {
            }
        }

        UpdateScaleRowUsable(selected, editable);
        UpdateDuplexHintForSelection();
    }

    private static bool IsScaleCapableRow(FileRow row)
    {
        var ext = System.IO.Path.GetExtension(row.Path).ToLowerInvariant();
        return ext is ".pdf" or ".doc" or ".docx" or ".docm" or ".rtf" or ".odt";
    }

    private static bool IsImageRow(FileRow row) => System.IO.Path.GetExtension(row.Path).ToLowerInvariant()
        is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp";

    private void UpdateScaleRowUsable(IReadOnlyList<FileRow> selected, bool editable)
    {
        _scaleRowUsable = editable && selected.Count > 0 && selected.All(IsScaleCapableRow);
        PanelScaleLabel.IsEnabled = _scaleRowUsable;
        PanelScaleModeBox.IsEnabled = _scaleRowUsable;
        var mode = ComboTag(PanelScaleModeBox);
        PanelScalePercentBox.IsEnabled = _scaleRowUsable && mode == PrintConfigSettings.ScalePercentMode;
        UpdateScaleHint();
    }

    private void UpdateScaleHint()
    {
        if (PanelScaleHintText is null) return;
        var mode = ComboTag(PanelScaleModeBox);
        var tip = mode switch
        {
            PrintConfigSettings.ScaleActual => "按 100% 物理尺寸，超出部分居中裁掉",
            PrintConfigSettings.ScalePercentMode => $"按 {PanelScalePercentBox.Text.Trim().TrimEnd('%')}% 出纸（10–400）",
            _ => "超出才缩，小页面不放大（默认）",
        };
        var suffix = _scaleRowUsable ? "；全局设置，下一批生效，表格不受影响": "（选中 PDF / Word 文件后可调）";
        PanelScaleHintText.Text = tip + suffix;
    }

    /// <summary>读取 print_config.json → 右侧「缩放」行（全局设置，与设置窗同源）；缺失/损坏按 fit/100。</summary>
    private void SyncScalePanelFromConfig()
    {
        if (PanelScaleModeBox is null) return;
        var (mode, percent) = ReadGlobalPrintScale();
        _syncingScalePanel = true;
        try
        {
            SelectComboByTag(PanelScaleModeBox, mode);
            PanelScalePercentBox.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
        }
        finally
        {
            _syncingScalePanel = false;
        }

        UpdateScaleRowUsable(SelectedRows(), _activeTab is not null && !_activeTab.IsFrozen);
    }

    private void OnPanelScaleModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingScalePanel || _activeTab is null) return;
        var mode = ComboTag(PanelScaleModeBox);
        if (mode.Length == 0) return;
        UpdateScaleRowUsable(SelectedRows(), !_activeTab.IsFrozen);
        CommitPanelScale(mode, percentOverride: null);
    }

    private void OnPanelScalePercentKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        CommitPanelScale(ComboTag(PanelScaleModeBox), PanelScalePercentBox.Text);
    }

    private void OnPanelScalePercentLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingScalePanel) return;
        CommitPanelScale(ComboTag(PanelScaleModeBox), PanelScalePercentBox.Text);
    }

    private void CommitPanelScale(string mode, string? percentOverride)
    {
        if (_syncingScalePanel || _activeTab is null || !_scaleRowUsable) return;
        var path = Path.Combine(SprintDataDirectory, "print_config.json");
        try
        {
            var document = PrintConfigStore.Read(path);
            var loaded = PrintConfigSettings.Read(document);
            var normalizedMode = mode is PrintConfigSettings.ScaleFit or PrintConfigSettings.ScaleActual or PrintConfigSettings.ScalePercentMode
                ? mode
                : loaded.ScaleMode;
            var percent = loaded.ScalePercent;
            var keys = new List<string>();
            if (normalizedMode != loaded.ScaleMode) keys.Add(SettingKeys.ScaleMode);
            if (normalizedMode == PrintConfigSettings.ScalePercentMode && percentOverride is not null)
            {
                var cleaned = percentOverride.Trim().TrimEnd('%').Trim();
                if (!int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out percent)
                    || percent < PrintConfigSettings.ScalePercentMin || percent > PrintConfigSettings.ScalePercentMax)
                {
                    StatusBlock.Text = $"缩放百分比必须是 {PrintConfigSettings.ScalePercentMin}–{PrintConfigSettings.ScalePercentMax} 的整数。";
                    PushLog("打印缩放：百分比非法（应为 10–400 的整数），已恢复原值。");
                    PanelScalePercentBox.Text = loaded.ScalePercent.ToString(CultureInfo.InvariantCulture) + "%";
                    UpdateScaleHint();
                    return;
                }

                if (percent != loaded.ScalePercent) keys.Add(SettingKeys.ScalePercent);
            }

            if (keys.Count == 0)
            {
                UpdateScaleHint();
                return;
            }

            var edited = loaded with { ScaleMode = normalizedMode, ScalePercent = percent };
            var written = PrintConfigSettingsWriter.ApplyTo(document, edited, keys).ToList();
            if (written.Count > 0) PrintConfigStore.Save(path, document);
            PanelScalePercentBox.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
            UpdateScaleHint();
            var modeLabel = normalizedMode switch
            {
                PrintConfigSettings.ScaleActual => "实际大小（100%）",
                PrintConfigSettings.ScalePercentMode => $"自定义 {percent}%",
                _ => "适合可打印区",
            };
            StatusBlock.Text = $"打印缩放：{modeLabel}（全局，下一批生效，表格不受影响）。";
            PushLog($"打印缩放：{modeLabel}（保存 {string.Join("/", written)}）");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            StatusBlock.Text = "打印缩放保存失败：" + exception.Message;
            PushLog("打印缩放保存失败：" + exception.Message);
        }
    }

    private void ApplyToSelectedRows(Action<FileRow> apply)
    {
        var selected = SelectedRows();
        if (selected.Count == 0) return;
        foreach (var row in selected) apply(row);
        RefreshTotals();
    }

    private void OnRowDuplexChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        var tag = ComboTag(RowDuplexCombo);
        if (tag.Length == 0) return;
        ApplyToSelectedRows(row => row.AgentDuplex = tag);
        UpdateDuplexHintForSelection();
    }

    private void OnRowDuplexModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        var tag = ComboTag(RowDuplexModeCombo);
        ApplyToSelectedRows(row => row.AgentDuplexMode = tag);
    }

    private void OnRowEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        var tag = ComboTag(RowEngineCombo);
        ApplyToSelectedRows(row =>
        {
            row.AgentEngine = tag;
            if (tag is "" or "browser" or "wkhtmltopdf" or "pandoc") row.AgentMdEngine = tag;
        });
    }

    private void OnRowImageOrientationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        var tag = ComboTag(RowImageOrientationCombo);
        if (tag.Length == 0) return;
        ApplyToSelectedRows(row => row.AgentImageOrientation = tag);
    }

    private void OnRowDpiChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        if (!int.TryParse(ComboTag(RowDpiCombo), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi)) return;
        dpi = dpi > 0 ? Math.Clamp(dpi, 72, 1200) : 0;
        ApplyToSelectedRows(row => row.AgentDpi = dpi);
        StatusBlock.Text = dpi > 0 ? $"该文件 DPI：{dpi}": "该文件 DPI：跟随全局（默认）";
    }

    /// <summary>「封面单独打印」开关：勾上默认预填 1，仅此时显示单面页输入行；取消清空单面页（= 关闭）。</summary>
    private void OnSimplexEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingRowUi) return;
        var selected = SelectedRows();
        if (selected.Count == 0) return;
        var on = SimplexEnabledCheck.IsChecked == true;
        foreach (var row in selected)
        {
            if (on)
            {
                if (string.IsNullOrWhiteSpace(row.SimplexPages)) row.SimplexPages = "1";
            }
            else
            {
                row.SimplexPages = "";
            }
        }

        SimplexPagesRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RefreshTotals();
        StatusBlock.Text = on
            ? "封面单独打印：已开启（默认预填第 1 页，可改多段如 1,16-23）。"
            : "封面单独打印：已关闭（整份按单/双面设置打印）。";
    }

    private void OnApplySheetLayoutClick(object sender, RoutedEventArgs e)
    {
        var options = new JsonObject
        {
            ["paper_size"] = ComboTag(SheetPaperBox) is { Length: > 0 } paper ? paper : "A4",
            ["orientation"] = ComboTag(SheetOrientationBox),
            ["fit"] = ComboTag(SheetFitBox) is { Length: > 0 } fit ? fit : "none",
            ["print_range"] = ComboTag(SheetPrintRangeBox) is { Length: > 0 } range ? range : "active",
            ["center_h"] = SheetCenterCheck.IsChecked == true,
            ["header"] = SheetHeaderBox.Text ?? "",
            ["footer"] = SheetFooterBox.Text ?? "",
            ["sheet"] = SheetNameBox.Text ?? "",
        };
        var targets = SelectedRows().Where(r => r.IsSpreadsheet).ToList();
        foreach (var row in targets) row.AgentXlsxOptionsJson = options.ToJsonString();
        StatusBlock.Text = targets.Count == 0
            ? "当前选中行里没有 Excel 文件。"
            : $"表格版式已应用到 {targets.Count} 个表格文件（下一次转换/打印读取）。";
        PushLog(targets.Count == 0 ? "表格版式：未选中 Excel 文件。": $"表格版式：已保存到 {targets.Count} 个文件。");
    }

    /// <summary>该行是否整份不需要背面（与 blank_split FileEntry.NeedsBackSide 同口径；页数未知按需要双面保守处理）。</summary>
    private static bool RowNeedsBackSide(FileRow row)
    {
        if (row.PageCount is not int pages || pages <= 0) return true;
        if (row.EffectiveDuplex != "on" || pages <= 1) return false;
        var simplex = CorePageRange.SimplexPageSet(row.PageRange, pages, row.SimplexPages);
        return simplex.Count < pages;
    }

    /// <summary>「单面文件优先打印」（对齐 Python _on_simplex_first）：整份单面的文件排到最前，≥2 个捆成一个集合；混合集合整块不动。</summary>
    private void OnSimplexFirstClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能调整打印顺序。";
            PushLog("标签页已固定，单面文件优先未调整顺序。");
            return;
        }

        var jobs = Files.ToList();
        if (jobs.Count < 2)
        {
            StatusBlock.Text = "至少要有两个文件才谈得上「单面优先」。";
            PushLog("ℹ 至少要有两个文件才谈得上「单面优先」");
            return;
        }

        try
        {
            var needBack = jobs.ToDictionary(row => row, RowNeedsBackSide);
            var bundleOf = jobs.ToDictionary(row => row, row => row.BundleId);
            var mixed = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var row in jobs)
            {
                var bundle = bundleOf[row];
                if (bundle.Length == 0) continue;
                mixed[bundle] = (mixed.TryGetValue(bundle, out var alreadyMixed) && alreadyMixed) || needBack[row];
            }

            var simplex = jobs.Where(row => !needBack[row]
                && (bundleOf[row].Length == 0 || !mixed[bundleOf[row]])).ToList();
            if (simplex.Count < 2)
            {
                StatusBlock.Text = "这一单里能整份单面打印的文件不足 2 个，不用调整顺序。";
                PushLog("ℹ 这一单里能整份单面打印的文件不足 2 个，不用调整顺序");
                return;
            }

            var picked = simplex.ToHashSet();
            var ordered = simplex.Concat(jobs.Where(row => !picked.Contains(row))).ToList();
            var newBundle = $"GRP-{DateTime.Now:HHmmss}-{++_bundleSequence:00}";
            foreach (var row in simplex) row.BundleId = newBundle;
            for (var i = 0; i < ordered.Count; i++)
            {
                var current = Files.IndexOf(ordered[i]);
                if (current != i && current >= 0) Files.Move(current, i);
            }

            SelectFileRange(0, simplex.Count - 1);
            RefreshTotals();
            StatusBlock.Text = $"单面文件优先：{simplex.Count} 个整份单面文件已排到最前并捆成集合。";
            PushLog($"单面文件优先：{simplex.Count} 个文件排到最前并捆绑为 {newBundle}（空白页率拆单口径）。");
        }
        catch (ArgumentException exception)
        {
            StatusBlock.Text = "单面文件优先：没能算出哪些文件是单面，本次未调整。";
            PushLog("单面优先判定失败，本次未调整：" + exception.Message);
        }
    }

    // ============================================================
    // 移动端风格页数选择器（页码范围 / 封面单面页）
    // ============================================================

    private void OnPickPageRangeClick(object sender, RoutedEventArgs e) => PickPagesForSelectedRow(simplexPages: false);

    private void OnPickSimplexPagesClick(object sender, RoutedEventArgs e) => PickPagesForSelectedRow(simplexPages: true);

    private void PickPagesForSelectedRow(bool simplexPages)
    {
        var row = SelectedRows().FirstOrDefault();
        if (row is null)
        {
            StatusBlock.Text = "请先选中一个文件，再打开页数选择器。";
            return;
        }

        if (row.PageCount is not int pages || pages <= 0)
        {
            StatusBlock.Text = "该文件页数尚未确认：请先等待引擎读取页数或手工填写页数，再用页数选择器。";
            PushLog($"页数选择器：{row.Label} 页数未知，未打开。");
            return;
        }

        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能修改页码范围。";
            return;
        }

        var title = simplexPages ? "选择封面 / 单面页": "选择页码范围";
        var picker = new Hn.Desktop.Interaction.PagePickerDialog(pages, simplexPages ? row.SimplexPages : row.PageRange, title) { Owner = this };
        if (picker.ShowDialog() != true) return;
        if (simplexPages)
        {
            row.SimplexPages = picker.Result;
            StatusBlock.Text = picker.Result.Length == 0
                ? $"封面 / 单面页：已清空（整份按单/双面设置打印）。"
                : $"封面 / 单面页：已选择 {picker.Result}（共 {pages} 页中选中的单面页）。";
            PushLog($"页数选择器：{row.Label} 封面/单面页 → {(picker.Result.Length == 0 ? "（空）": picker.Result)}");
        }
        else
        {
            row.PageRange = picker.Result;
            StatusBlock.Text = picker.Result.Length == 0
                ? $"页码范围：全部页（共 {pages} 页）。"
                : $"页码范围：已选择 {picker.Result}（共 {pages} 页）。";
            PushLog($"页数选择器：{row.Label} 页码范围 → {(picker.Result.Length == 0 ? "全部页": picker.Result)}");
        }

        RefreshTotals();
        UpdateRowSelectionUi();
    }

    // ============================================================
    // 顶栏：打印机 / 全局 DPI
    // ============================================================

    private void LoadPrinters()
    {
        _loadingPrinters = true;
        try
        {
            var previous = PrinterBox.SelectedItem as string;
            var list = new List<string> { DefaultPrinterLabel };
            try
            {
                foreach (string name in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
                {
                    if (!string.IsNullOrWhiteSpace(name) && !list.Contains(name)) list.Add(name);
                }
            }
            catch (Exception)
            {
                // 无打印服务/无队列环境：只保留系统默认项。
            }

            PrinterBox.ItemsSource = list;
            PrinterBox.SelectedItem = previous is not null && list.Contains(previous) ? previous : list[0];
        }
        finally
        {
            _loadingPrinters = false;
        }
    }

    private static string ResolveDefaultPrinterName()
    {
        try
        {
            var settings = new System.Drawing.Printing.PrinterSettings();
            return settings.IsValid ? settings.PrinterName : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private string SelectedPrinterName()
    {
        if (PrinterBox.SelectedIndex > 0 && PrinterBox.SelectedItem is string name && name != DefaultPrinterLabel)
        {
            return name;
        }

        return ResolveDefaultPrinterName();
    }

    private void OnRefreshPrintersClick(object sender, RoutedEventArgs e)
    {
        LoadPrinters();
        UpdatePrinterDependentUi();
        StatusBlock.Text = $"打印机队列已刷新：共 {Math.Max(0, PrinterBox.Items.Count - 1)} 台可用。";
        PushLog($"刷新打印机队列：{Math.Max(0, PrinterBox.Items.Count - 1)} 台可用。");
    }

    private void OnPrinterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPrinters) return;
        UpdatePrinterDependentUi();
        if (PrinterBox.SelectedItem is string name)
        {
            PushLog($"打印队列：已选择「{name}」。");
        }
    }

    /// <summary>换选打印机后重判显隐：攒批模式按钮仅手动双面队列可见（能力来自本地档案，缺省按自动双面/不显示）。</summary>
    private void UpdatePrinterDependentUi()
    {
        var manual = IsManualDuplexPrinter();
        StackModeButton.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        UpdateDuplexHintForSelection();
    }

    /// <summary>当前顶栏所选打印队列是否已人工确认「手动翻纸」（printer_profiles.json auto_duplex=manual）。</summary>
    private bool IsManualDuplexPrinter()
    {
        var name = PrinterBox.SelectedIndex > 0 ? PrinterBox.SelectedItem as string ?? "": "";
        try
        {
            var profilesPath = System.IO.Path.Combine(SprintDataDirectory, "printer_profiles.json");
            if (name.Length > 0 && File.Exists(profilesPath) && JsonNode.Parse(File.ReadAllText(profilesPath)) is JsonObject root
                && root["queues"] is JsonObject queues && queues[name] is JsonObject profile
                && profile["auto_duplex"] is JsonValue value && value.TryGetValue<string>(out var capability))
            {
                return capability == "manual";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
        }

        return false;
    }

    private void UpdateDuplexComboLabel(bool manual)
    {
        if (RowDuplexCombo?.Items.Count > 0 && RowDuplexCombo.Items[0] is ComboBoxItem item)
        {
            var want = manual ? "双面（手动翻纸）": "双面打印";
            if (!Equals(item.Content as string, want)) item.Content = want;
        }
    }

    /// <summary>对齐 Python：仅人工确认手动翻纸的机型、选中可真双面的文件、且当前选的是双面时，才显示分两趟提示。</summary>
    private void UpdateDuplexHintForSelection()
    {
        if (RowDuplexCombo is null || DuplexHintText is null) return;
        var manual = IsManualDuplexPrinter();
        UpdateDuplexComboLabel(manual);
        var selected = SelectedRows();
        var usable = _activeTab is { IsFrozen: false } && selected.Count > 0
            && selected.All(row => row.PageCount != 1 && !IsImageRow(row));
        var duplexOn = selected.Count > 0 && selected[0].AgentDuplex == "on";
        DuplexHintText.Visibility = manual && usable && duplexOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateGlobalDpiFromCombo()
    {
        if (DpiBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag as string, out var dpi))
        {
            _globalDpi = Math.Max(0, dpi);
        }
    }

    private void OnGlobalDpiChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DpiBox.SelectedItem is null) return;
        UpdateGlobalDpiFromCombo();
        if (StatusBlock is null) return;
        StatusBlock.Text = _globalDpi > 0 ? $"全局 DPI：{_globalDpi}": "全局 DPI：自动（设备原生）";
    }

    // ============================================================
    // 开始打印 / 云端连接
    // ============================================================

    private async void OnStartPrintClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已完成并冻结（只读）；请点「+」新建标签页。";
            return;
        }

        if (Files.Count == 0)
        {
            PushLog("打印：文件列表为空。");
            StatusBlock.Text = "文件列表为空：请先添加文件。";
            return;
        }

        var printerName = SelectedPrinterName();
        if (string.IsNullOrWhiteSpace(printerName))
        {
            MessageBox.Show(this, "未找到可用的打印机队列。请在顶栏选择打印队列，或在系统设置中添加打印机。", "开始打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusBlock.Text = "未选择打印机";
            return;
        }

        _activeTab.PrintStartedAt = DateTime.Now;
        var mode = Files.Any(row => row.EffectiveDuplex == "on") ? PrintSequenceMode.AutoDuplex : PrintSequenceMode.Simplex;
        var gate = new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printerName);
        if (!await ConfirmPrevOrderGateAsync().ConfigureAwait(true))
        {
            return;
        }

        PrintButton.IsEnabled = false;
        PrintProgressBar.Value = 5;
        StatusBlock.Text = $"正在开始打印（{printerName}，共 {Files.Count} 个文件）…";
        PushLog($"开始打印：打印机「{printerName}」，{Files.Count} 个文件，模式 {mode}。");
        try
        {
            var snapshot = await RunPrintSprintAsync(gate, mode).ConfigureAwait(true);
            if (snapshot.Phase == PrintJobPhase.Completed)
            {
                PrintProgressBar.Value = 100;
                _activeTab.IsFrozen = true;
                StatusBlock.Text = "打印完成：标签页已冻结（只读）。";
                PushLog("打印完成，标签页已冻结。");
                if (snapshot.IsManualDuplex && gate.IsPhysical)
                {
                    var estimate = _printCoordinator?.LastManualTiming?.EstimateSeconds ?? 0;
                    if (estimate > 0)
                    {
                        _prevOrderWatchDeadline = DateTime.UtcNow.AddSeconds(estimate + 30);
                        _prevOrderEstimateSeconds = estimate;
                        _prevOrderLabel = snapshot.Label ?? "";
                        PushLog($"出纸观察：上一单第 2 趟预估 {estimate:0.#} 秒（+30 秒宽限），期内开始下一单会先确认出纸是否完成。");
                    }
                }
            }
            else
            {
                PrintProgressBar.Value = 0;
                StatusBlock.Text = $"打印结束：{snapshot.Phase}" + (snapshot.Error is null ? string.Empty : "；" + snapshot.Error);
                PushLog("打印结束：" + snapshot.Phase + (snapshot.Error is null ? string.Empty : "；" + snapshot.Error));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PrintProgressBar.Value = 0;
            StatusBlock.Text = "打印异常：" + exception.Message;
            PushLog("打印异常：" + exception.Message);
            MessageBox.Show(this, "打印异常：" + exception.Message, "开始打印", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            PrintButton.IsEnabled = !_activeTab.IsFrozen;
        }
    }

    /// <summary>
    /// D-4 上一单仍在出纸确认：在上一单第 2 趟出纸观察窗（预估+30秒宽限）内开始下一单时，
    /// 要求操作员确认（放行并记样本）、跳过本批（本单一个字节都不发）或等待到点自动放行（不记样本）。
    /// </summary>
    private async Task<bool> ConfirmPrevOrderGateAsync()
    {
        if (_prevOrderWatchDeadline == default || DateTime.UtcNow >= _prevOrderWatchDeadline) return true;
        if (!IsVisible || IsHeadlessInvocation()) return true;
        await Task.CompletedTask.ConfigureAwait(true);
        var dialog = new Hn.Desktop.Interaction.PrevOrderDialog(_activeTab.OrderNumber, _prevOrderLabel, _prevOrderEstimateSeconds) { Owner = this };
        dialog.ShowDialog();
        switch (dialog.Outcome)
        {
            case "confirmed":
                _prevOrderWatchDeadline = default;
                PushLog("出纸观察：操作员确认上一单已出完，放行下一单。");
                return true;
            case "expired":
                _prevOrderWatchDeadline = default;
                PushLog("出纸观察：等待到宽限结束自动放行下一单（未人工确认）。");
                return true;
            default:
                StatusBlock.Text = "已跳过本批：上一单可能仍在出纸，本单尚未开始打印。";
                PushLog("出纸观察：操作员选择跳过本批（未向打印机发送任何字节）。");
                return false;
        }
    }

    private async void OnConnectCloudClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var document = PrintConfigStore.Read(AppPaths.PrintConfigPath);
            var options = CloudClientOptions.FromConfig(document.Root, AppPaths.DataDirectory);
            if (!options.IsConfigured)
            {
                StatusBlock.Text = "云端未配置：请到 选项 → 设置… 填写云端地址与令牌。";
                PushLog("云端：未配置（未发起网络请求）。");
                return;
            }

            await EnsureCloudRuntimeAsync().ConfigureAwait(true);
            UpdateCloudBadge();
            OnCloudTasksClick(sender, e);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            StatusBlock.Text = "连接云端失败：" + exception.Message;
            PushLog("云端连接失败：" + exception.Message);
        }
    }

    internal void UpdateCloudBadge()
    {
        var runtime = _ownedCloudRuntime;
        CloudStatusText.Text = runtime is null
            ? "未连接"
            : runtime.Session.State switch
            {
                RealtimeChannelState.Connected => "已连接",
                RealtimeChannelState.Connecting => "连接中…",
                RealtimeChannelState.Reconnecting => "重连中…",
                RealtimeChannelState.Faulted => "连接异常",
                _ => "未连接",
            };
        try
        {
            var pending = new CloudStatusOutbox(CloudStatusOutbox.PathForDataDirectory(SprintDataDirectory)).ReadAll().Count;
            OfflineOrdersButton.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            OfflineOrdersButton.Content = $"离线未同步 {pending}";
            if (OfflineOrdersMenuItem is not null)
            {
                OfflineOrdersMenuItem.Header = pending > 0 ? $"离线未同步订单…（{pending}）(_O)": "离线未同步订单…(_O)";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            OfflineOrdersButton.Visibility = Visibility.Collapsed;
        }
        UpdateRemedyMenuBadge();
    }
}
