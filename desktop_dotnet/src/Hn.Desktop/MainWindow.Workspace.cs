using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hn.Cloud;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Presentation;
using Hn.Core.Printing;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.ViewModels;
using Hn.Documents.Presentation;
using Hn.Persistence;
using Hn.Printing;
using Hn.Raster;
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
    private bool _nupRowUsable;
    private bool _collateRowUsable;
    private DateTime _prevOrderWatchDeadline;
    private double _prevOrderEstimateSeconds;
    private string _prevOrderLabel = "";
    private string _prevOrderPrinterName = "";
    private int _prevOrderSheets;
    private DateTime _prevOrderStartedAtUtc;
    private readonly Queue<int> _sessionAutoQueueIds = new();
    private readonly HashSet<MainTab> _printingTabs = new();
    private readonly Dictionary<FileRow, string> _blankTailSavedRanges = new();
    private System.Windows.Threading.DispatcherTimer? _copyPriceFeedbackTimer;
    private readonly Dictionary<string, decimal> _urgencyPrices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, decimal> _deliveryPercentages = new(StringComparer.Ordinal);
    private string _defaultDeliveryLocation = "1号楼北楼";
    private bool _loadingDeliveryOptions;

    private void InitializeWorkspace()
    {
        LogList.ItemsSource = Logs;
        LoadDeliveryOptionsFromConfig();
        LoadMembersFromConfig();
        OwnerCombo.DropDownOpened += (_, _) => _ = RefreshCloudMembersAsync();
        foreach (var box in new[] { SheetPaperBox, SheetOrientationBox, SheetFitBox, SheetPrintRangeBox,
                                    RowDuplexCombo, RowDuplexModeCombo, RowEngineCombo, RowDpiCombo,
                                    RowImageOrientationCombo, PanelScaleModeBox,
                                    RowColorModeCombo, RowPagesPerSheetCombo, RowCollateCombo,
                                    PptLayoutCombo, PptSlidesPerPageCombo, PptOrderCombo, PptOrientationCombo })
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
        }
        finally
        {
            _syncingTabUi = false;
        }

        PrintProgressBar.Value = 0;
        UpdateGlobalDpiFromCombo();
        UpdateCloudBadge();
        UpdatePrinterDependentUi();
        CheckStartupQueuedBatches();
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

    /// <summary>启动时检查磁盘上遗留的待续打队列（硬规矩 15：绝不自动打印，只提醒操作员手动继续队列）。</summary>
    private void CheckStartupQueuedBatches()
    {
        try
        {
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var snapshot = PrintQueueStore.Read(configPath);
            if (snapshot.Readable && snapshot.HasQueue)
            {
                var resumable = PrintQueueStore.BuildResumeView(snapshot).Count(b => b.CanResume);
                PushLog($"打印队列：检测到上次遗留的 {snapshot.Count} 个排队批次（可续打 {resumable} 批，已按安全规则暂停；如需续打请点「攒批列表 → 继续队列」）。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }
        finally
        {
            SyncStackListButton();
        }
    }

    /// <summary>补救窗解决/作废后清除对应行的待补救标记，并刷新菜单角标。</summary>
    internal void ClearRemedyPendingForRecord(string remedyId)
    {
        if (string.IsNullOrWhiteSpace(remedyId)) return;
        foreach (var tab in _tabs)
        {
            foreach (var row in tab.Files)
            {
                if (string.Equals(row.RemedyPending, remedyId, StringComparison.Ordinal))
                {
                    row.RemedyPending = "";
                }
            }
        }

        UpdateRemedyMenuBadge();
    }

    /// <summary>D-12：是否开启「保存转换副本到桌面」——读/写 print_config.json 的 keep_temp_pdf。</summary>
    private void OnSaveConvertedCopyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConvertedCopyPrompt) return;
        var want = SaveConvertedCopyCombo.SelectedIndex == 1;
        if (want)
        {
            var answer = AppMessageBox.Show(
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
        // 新标签页默认归属本机所属人（未绑定/未下发时为空，由后续成员同步兜底到首位成员）。
        var tab = new MainTab
        {
            TabId = ++_nextTabId,
            DeliveryLocation = _defaultDeliveryLocation,
            OwnerName = GetDeviceOwnerName(),
            OwnerAutoAssigned = true,
        };
        _tabs.Add(tab);
        return tab;
    }

    internal MainTab ActiveTab => _activeTab;

    internal decimal TotalForTab(MainTab tab)
    {
        foreach (var row in tab.Files) ApplyRowPrices(row);
        var baseTotal = tab.Files.Sum(row => row.CostValue);
        var delivery = tab.DeliveryEnabled ? DeliveryFeeFor(baseTotal, tab.DeliveryLocation) : 0m;
        return baseTotal + delivery
               + (tab.Urgency != "低" && _urgencyPrices.TryGetValue(tab.Urgency, out var urgency) ? urgency : 0m)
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

    private readonly List<string> _cloudMembers = new();
    private string _cloudStateOwnerName = "";
    private bool _membersRefreshInFlight;
    private static readonly string[] PlaceholderOwnerNames = { "张三", "李四", "王五" };

    private static bool IsPlaceholderOwnerName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        return trimmed.Length > 0 && PlaceholderOwnerNames.Contains(trimmed, StringComparer.Ordinal);
    }

    /// <summary>本机所属人（本设备绑定成员）：优先云端 printer_state 最新下发，回退配置 cloud_owner_name。</summary>
    internal string GetDeviceOwnerName()
    {
        var stateOwner = (_cloudStateOwnerName ?? "").Trim();
        if (stateOwner.Length > 0) return stateOwner;
        try
        {
            var doc = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            return (doc.GetString("cloud_owner_name") ?? "").Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return "";
        }
    }

    /// <summary>从 print_config.json 读取缓存成员列表（cloud_members）与本机所属人（cloud_owner_name）填充归属下拉。</summary>
    internal void LoadMembersFromConfig()
    {
        var members = new List<string>();
        var defaultOwner = "";
        try
        {
            var doc = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            if (doc.Root["cloud_members"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    if (node is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        var trimmed = s.Trim();
                        if (trimmed.Length > 0 && !IsPlaceholderOwnerName(trimmed) && !members.Contains(trimmed, StringComparer.Ordinal))
                        {
                            members.Add(trimmed);
                        }
                    }
                }
            }

            defaultOwner = (doc.GetString("cloud_owner_name") ?? "").Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        ApplyCloudMembers(members, saveToConfig: false, preferredOwner: defaultOwner);
    }

    /// <summary>
    /// 用云端收支配置或缓存成员列表刷新「归属」下拉（与 Python _update_owner_combo_items 同口径）：
    /// 可编辑页的归属为空/无效时默认取本机所属人（不在名单时退回首位成员），用户已明确选过的成员保持不变；
    /// 冻结页/云端订单页只展示历史归属，不回写。
    /// </summary>
    internal void ApplyCloudMembers(IReadOnlyList<string> members, bool saveToConfig = false, string? preferredOwner = null)
    {
        if (OwnerCombo is null) return;
        var clean = members
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Where(m => !IsPlaceholderOwnerName(m))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        _cloudMembers.Clear();
        _cloudMembers.AddRange(clean);

        if (saveToConfig)
        {
            try
            {
                var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
                var doc = PrintConfigStore.Read(configPath);
                // 成员名单未变化（例如每次主窗激活/归属下拉刷新）时不重写 print_config.json，
                // 避免每次激活都把 .bak 覆盖成当前配置、冲掉真正的上一版备份。
                var existing = doc.Root["cloud_members"] as JsonArray;
                var unchanged = existing is not null && existing.Count == clean.Count;
                if (unchanged)
                {
                    for (var i = 0; i < clean.Count; i++)
                    {
                        if (existing![i] is not JsonValue value
                            || !value.TryGetValue<string>(out var savedName)
                            || !string.Equals(savedName, clean[i], StringComparison.Ordinal))
                        {
                            unchanged = false;
                            break;
                        }
                    }
                }

                if (!unchanged)
                {
                    var arr = new JsonArray();
                    foreach (var name in clean) arr.Add(name);
                    doc.Root["cloud_members"] = arr;
                    PrintConfigStore.Save(configPath, doc);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
            }
        }

        SyncOwnerComboForActiveTab(preferredOwner);
        if (_activeTab is not null) ApplyTabEditability();
    }

    /// <summary>按当前成员名单与本机所属人重建归属下拉（保留有效已选归属；无成员时只显示「（无成员）」）。</summary>
    private void SyncOwnerComboForActiveTab(string? preferredOwner = null)
    {
        if (OwnerCombo is null) return;
        var candidates = _cloudMembers;
        var preferred = !string.IsNullOrWhiteSpace(preferredOwner) ? preferredOwner!.Trim() : GetDeviceOwnerName();
        var tab = _activeTab;

        var comboItems = new List<string>();
        var displayOwner = "";
        var locked = false;
        if (tab is null)
        {
            comboItems.AddRange(candidates);
            displayOwner = preferred.Length > 0 && candidates.Contains(preferred, StringComparer.Ordinal) ? preferred : "";
        }
        else
        {
            locked = tab.IsFrozen || IsTabFromCloud(tab);
            var tabOwner = (tab.OwnerName ?? "").Trim();
            if (locked)
            {
                comboItems.AddRange(candidates);
                displayOwner = tabOwner;
                if (displayOwner.Length > 0 && !comboItems.Contains(displayOwner, StringComparer.Ordinal))
                {
                    comboItems.Insert(0, displayOwner);
                }
            }
            else if (candidates.Count > 0)
            {
                comboItems.AddRange(candidates);
                if (tabOwner.Length > 0 && !IsPlaceholderOwnerName(tabOwner) && candidates.Contains(tabOwner, StringComparer.Ordinal))
                {
                    displayOwner = tabOwner;
                }
                else
                {
                    displayOwner = preferred.Length > 0 && candidates.Contains(preferred, StringComparer.Ordinal) ? preferred : candidates[0];
                    tab.OwnerAutoAssigned = true;
                }
            }
            else
            {
                displayOwner = "";
                tab.OwnerAutoAssigned = true;
            }
        }

        _syncingTabUi = true;
        try
        {
            OwnerCombo.Items.Clear();
            OwnerCombo.Items.Add(new ComboBoxItem { Content = "（无成员）", Tag = "" });
            foreach (var name in comboItems)
            {
                if (name.Length == 0) continue;
                OwnerCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            }

            SelectComboByTag(OwnerCombo, displayOwner);
            if (tab is not null && !locked && !string.Equals(tab.OwnerName, displayOwner, StringComparison.Ordinal))
            {
                tab.OwnerName = displayOwner;
            }
        }
        finally
        {
            _syncingTabUi = false;
        }
    }

    /// <summary>本地模式成员名单：读 print_data.json 的 config.members[].name（清洗占位名/去重）。文件缺失或损坏返回 null。</summary>
    private IReadOnlyList<string>? ReadLocalFinanceMemberNames()
    {
        var path = Path.Combine(SprintDataDirectory, "print_data.json");
        if (!File.Exists(path)) return null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root
                || root["config"] is not JsonObject config
                || config["members"] is not JsonArray members)
            {
                return Array.Empty<string>();
            }

            var names = new List<string>();
            foreach (var node in members)
            {
                if (node is JsonObject member
                    && member["name"] is JsonValue nameValue
                    && nameValue.TryGetValue<string>(out var name))
                {
                    var trimmed = name.Trim();
                    if (trimmed.Length > 0 && !IsPlaceholderOwnerName(trimmed) && !names.Contains(trimmed, StringComparer.Ordinal))
                    {
                        names.Add(trimmed);
                    }
                }
            }

            return names;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 云端未连接/未启用时的本地成员刷新（对齐 Python _refresh_owner_names_from_local）：
    /// 从 print_data.json 读取收支成员；文件不存在或名单为空时保留现有名单（云端离线缓存或初始空态），不清空。
    /// </summary>
    private void RefreshLocalMembersFromDataFile()
    {
        var members = ReadLocalFinanceMemberNames();
        if (members is null || members.Count == 0) return;
        ApplyCloudMembers(members, saveToConfig: true, preferredOwner: GetDeviceOwnerName());
    }

    /// <summary>云端启用且非「管理员自行打印」时校验归属成员非空（对齐 Python 成员闸门）。</summary>
    internal string ValidateMemberGate(MainTab tab, string actionName)
    {
        if (tab.IsAdminPrint || !string.IsNullOrWhiteSpace(tab.OwnerName)) return "";
        if (!ReadCloudOptions().Enabled) return "";
        return $"{actionName}：云端模式下请先在左下角选择订单归属成员，或勾选「管理员自行打印」。";
    }

    /// <summary>统一计算标签页费用明细（含文件费 + 加急 + 首页 + 派送），保证界面展示、复制价格与上报同口径。</summary>
    internal (decimal Total, decimal BaseTotal, decimal UrgencyExtra, decimal CoverExtra, decimal DeliveryExtra, decimal DeliveryPercent, int Sheets, int Blanks) ComputeTabTotal(MainTab tab)
    {
        decimal baseTotal = 0m;
        var sheets = 0;
        var blanks = 0;
        foreach (var row in tab.Files)
        {
            ApplyRowPrices(row);
            baseTotal += row.CostValue;
            var info = RowSheetInfo(row);
            var copies = row.Copies ?? 1;
            sheets += info.SheetsPerCopy * copies;
            blanks += info.BlanksPerCopy * copies;
        }

        var urgencyExtra = tab.Urgency != "低" && _urgencyPrices.TryGetValue(tab.Urgency, out var u) ? u : 0m;
        var coverExtra = tab.CoverPageEnabled ? _coverPagePrice : 0m;
        var deliveryPercent = DeliveryPercentFor(tab.DeliveryLocation);
        var deliveryExtra = tab.DeliveryEnabled ? DeliveryFeeFor(baseTotal, tab.DeliveryLocation) : 0m;
        var total = baseTotal + urgencyExtra + coverExtra + deliveryExtra;
        return (total, baseTotal, urgencyExtra, coverExtra, deliveryExtra, deliveryPercent, sheets, blanks);
    }

    /// <summary>
    /// 单行（每一份）的物理张数与空白背面张数：页码范围取有效页 → N-up 折叠成物理面数 →
    /// 双面按 2 面 1 张（N-up&gt;1 时忽略封面单面页，对齐计费口径）。页数未知返回全 0。
    /// </summary>
    private static (int EffectivePages, int SheetsPerCopy, int BlanksPerCopy) RowSheetInfo(FileRow row)
    {
        if (row.PageCount is not int pages || pages <= 0) return (0, 0, 0);
        try
        {
            var selectedCount = CorePageRange.Count(row.PageRange, pages);
            if (selectedCount <= 0) selectedCount = pages;
            var nup = row.EffectivePagesPerSheet;
            var physical = nup > 1 ? NupLayout.PageCount(selectedCount, nup) : selectedCount;
            if (physical <= 0) return (selectedCount, 0, 0);
            if (row.EffectiveDuplex == "on" && physical > 1)
            {
                if (nup > 1)
                {
                    var pairs = physical / 2;
                    var remainder = physical % 2;
                    return (physical, pairs + remainder, remainder > 0 ? 1 : 0);
                }

                var selected = CorePageRange.SelectedPages(row.PageRange, pages);
                if (selected.Count == 0) selected = Enumerable.Range(1, pages).ToList();
                var simplex = CorePageRange.SimplexPageSet(row.PageRange, pages, row.SimplexPages);
                var (d, r) = ManualDuplexPlanner.ChargeUnits(selected, simplex);
                return (selectedCount, d + r, r > 0 ? 1 : 0);
            }

            return (nup > 1 ? physical : selectedCount, physical, 0);
        }
        catch (ArgumentException)
        {
            return (0, 0, 0);
        }
    }

    /// <summary>为本地标签页确保订单号：云端在线优先调 POST /api/next_order_number 预占正式单号，否则生成统一 -L 本地单号。</summary>
    internal async Task<string> EnsureTabOrderNumberAsync(MainTab tab)
    {
        if (!string.IsNullOrWhiteSpace(tab.OrderNumber)) return tab.OrderNumber;
        if (!IsTabFromCloud(tab) && _ownedCloudRuntime is { IsRunning: true, Session.State: RealtimeChannelState.Connected } runtime)
        {
            try
            {
                var payload = BuildLocalOrderPayload(tab, orderNumberOverride: "");
                var reserved = await runtime.ReserveOrderNumberAsync(payload).ConfigureAwait(true);
                if (reserved.Success && !string.IsNullOrWhiteSpace(reserved.OrderNumber))
                {
                    tab.OrderNumber = reserved.OrderNumber;
                    tab.IsOrderReserved = true;
                    PushLog($"订单号已向云端预占：{tab.OrderNumber}");
                    return tab.OrderNumber;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                PushLog("向云端预占订单号失败，降级使用本地单号：" + exception.Message);
            }
        }

        var localNo = $"HN{DateTime.Now:yyyyMMdd}-L{DateTime.Now:HHmmssfff}";
        tab.OrderNumber = localNo;
        tab.IsOrderReserved = false;
        return localNo;
    }

    internal JsonObject BuildLocalOrderPayload(MainTab tab, string? orderNumberOverride = null)
    {
        var summary = ComputeTabTotal(tab);
        var filesArr = new JsonArray();
        var colorPages = 0;
        var colorSheets = 0;
        var bwPages = 0;
        var bwSheets = 0;
        foreach (var row in tab.Files)
        {
            var pageCount = row.PageCount ?? 0;
            var copies = row.Copies ?? 1;
            var nup = row.EffectivePagesPerSheet;
            var simplexPages = nup > 1 ? "" : (row.SimplexPages ?? "");
            var colorMode = row.EffectiveColorMode;
            var (eff, perSheets) = Hn.LocalServer.SettlementMath.FileSheets(
                pageCount, row.EffectiveDuplex, row.PageRange ?? "", simplexPages, nup);
            if (colorMode == ColorModes.Color)
            {
                colorPages += eff * copies;
                colorSheets += perSheets * copies;
            }
            else
            {
                bwPages += eff * copies;
                bwSheets += perSheets * copies;
            }

            filesArr.Add(new JsonObject
            {
                ["file_name"] = row.Label,
                ["pages"] = pageCount,
                ["page_count"] = pageCount,
                ["copies"] = copies,
                ["duplex"] = row.EffectiveDuplex == "on" ? "on" : "off",
                ["page_range"] = row.PageRange ?? "",
                ["simplex_pages"] = simplexPages,
                ["color_mode"] = colorMode,
                ["collate"] = row.EffectiveCollate,
                ["pages_per_sheet"] = nup,
                ["ppt_options"] = ParseJsonObjectOrEmpty(row.IsPresentation ? row.AgentPptOptionsJson : "{}"),
                ["cost"] = (double)row.CostValue,
            });
        }

        return new JsonObject
        {
            ["order_number"] = orderNumberOverride ?? tab.OrderNumber ?? "",
            ["owner_name"] = tab.OwnerName ?? "",
            ["is_admin_print"] = tab.IsAdminPrint ? 1 : 0,
            ["total_cost"] = (double)summary.Total,
            ["base_cost"] = (double)summary.BaseTotal,
            ["delivery_enabled"] = tab.DeliveryEnabled ? 1 : 0,
            ["delivery_location"] = tab.DeliveryLocation ?? "",
            ["delivery_fee"] = (double)summary.DeliveryExtra,
            ["urgency"] = tab.Urgency ?? "低",
            ["urgency_fee"] = (double)summary.UrgencyExtra,
            ["cover_page"] = tab.CoverPageEnabled ? 1 : 0,
            ["cover_page_fee"] = (double)summary.CoverExtra,
            ["remark"] = tab.Remark ?? "",
            ["total_page_count"] = colorPages + bwPages,
            ["total_sheet_count"] = colorSheets + bwSheets,
            ["color_pages"] = colorPages,
            ["color_sheets"] = colorSheets,
            ["bw_pages"] = bwPages,
            ["bw_sheets"] = bwSheets,
            ["has_color"] = colorPages > 0,
            ["files"] = filesArr,
        };
    }

    internal static JsonObject ParseJsonObjectOrEmpty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return new JsonObject();
        }
    }

    /// <summary>本地打印完成后上报 /api/local_orders；离线或失败时持久写入 SQLite offline_orders.db 等待补报。</summary>
    internal async Task ReportCompletedLocalOrderAsync(MainTab tab)
    {
        if (IsTabFromCloud(tab) || tab.Files.Count == 0) return;
        var orderNo = await EnsureTabOrderNumberAsync(tab).ConfigureAwait(true);
        tab.IsOrderReserved = false;
        if (!ReadCloudOptions().Enabled) return;

        var payload = BuildLocalOrderPayload(tab, orderNo);
        var runtime = _ownedCloudRuntime;
        if (runtime is { IsRunning: true, Session.State: RealtimeChannelState.Connected })
        {
            try
            {
                var result = await runtime.SubmitLocalOrderAsync(payload).ConfigureAwait(true);
                if (result.Success)
                {
                    if (!string.IsNullOrWhiteSpace(result.OrderNumber) && tab.OrderNumber != result.OrderNumber)
                    {
                        tab.OrderNumber = result.OrderNumber;
                    }

                    PushLog($"本地订单已同步至云端：{tab.OrderNumber}");
                    UpdateCloudBadge();
                    return;
                }

                OfflineOrderStore.ForDataDirectory(SprintDataDirectory).Enqueue(orderNo, tab.OwnerName, payload, result.Message);
                PushLog($"本地订单云端上报失败（{result.Message}），已存入离线库 offline_orders.db 待补报。");
                UpdateCloudBadge();
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                OfflineOrderStore.ForDataDirectory(SprintDataDirectory).Enqueue(orderNo, tab.OwnerName, payload, exception.Message);
                PushLog("本地订单云端上报异常，已存入离线库 offline_orders.db 待补报：" + exception.Message);
                UpdateCloudBadge();
                return;
            }
        }

        OfflineOrderStore.ForDataDirectory(SprintDataDirectory).Enqueue(orderNo, tab.OwnerName, payload, "离线暂存");
        PushLog($"当前未连接云端：本地订单 {orderNo} 已存入离线库 offline_orders.db，重连后自动补报。");
        UpdateCloudBadge();
    }

    internal async Task AbandonTabReservedOrderAsync(MainTab tab)
    {
        if (!tab.IsOrderReserved || string.IsNullOrWhiteSpace(tab.OrderNumber)) return;
        var orderNo = tab.OrderNumber;
        tab.IsOrderReserved = false;
        var runtime = _ownedCloudRuntime;
        if (runtime is null) return;
        try
        {
            var result = await runtime.AbandonReservedOrderAsync(orderNo).ConfigureAwait(false);
            DispatchLog(result.Success ? $"已放弃未打印预占订单：{orderNo}" : $"放弃预占订单 {orderNo} 未成功：{result.Message}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog($"放弃预占订单 {orderNo} 异常：" + exception.Message);
        }
    }

    internal void AbandonAllReservedOrdersOnExit()
    {
        var reserved = _tabs.Where(t => t.IsOrderReserved && !t.IsFrozen && !string.IsNullOrWhiteSpace(t.OrderNumber)).ToList();
        if (reserved.Count == 0 || _ownedCloudRuntime is null) return;
        foreach (var tab in reserved)
        {
            _ = Task.Run(async () => await AbandonTabReservedOrderAsync(tab).ConfigureAwait(false));
        }
    }

    /// <summary>保存未完成标签页、所选打印机、全局 DPI、攒批开关与自动弹出勾选到 workspace_state.json。</summary>
    internal void SaveWorkspaceState()
    {
        try
        {
            var state = new SavedWorkspaceState
            {
                SelectedPrinter = PrinterBox?.SelectedIndex > 0 && PrinterBox.SelectedItem is string p ? p : "",
                GlobalDpi = _globalDpi,
                StackMode = StackModeCheck?.IsChecked == true,
                AutoPopupPrintList = AutoPopupPrintListCheck?.IsChecked != false,
                ActiveTabIndex = Math.Max(0, _tabs.IndexOf(_activeTab)),
            };

            foreach (var tab in _tabs)
            {
                if (tab.IsFrozen || IsTabFromCloud(tab)) continue;
                var savedTab = new SavedWorkspaceTab
                {
                    Title = tab.Title,
                    OrderNumber = tab.OrderNumber,
                    IsOrderReserved = tab.IsOrderReserved,
                    OwnerName = tab.OwnerName,
                    IsAdminPrint = tab.IsAdminPrint,
                    DeliveryEnabled = tab.DeliveryEnabled,
                    DeliveryLocation = tab.DeliveryLocation,
                    Urgency = tab.Urgency,
                    CoverPageEnabled = tab.CoverPageEnabled,
                    Remark = tab.Remark,
                };
                foreach (var row in tab.Files)
                {
                    savedTab.Files.Add(new SavedWorkspaceFile
                    {
                        Path = row.Path,
                        StagedPath = row.StagedPath,
                        CopiesText = row.CopiesText,
                        Duplex = row.AgentDuplex,
                        DuplexMode = row.AgentDuplexMode,
                        PageRange = row.PageRange,
                        SimplexPages = row.SimplexPages,
                        ColorMode = row.EffectiveColorMode,
                        Collate = row.Collate,
                        PagesPerSheet = row.EffectivePagesPerSheet,
                        Engine = row.AgentEngine,
                        Dpi = row.AgentDpi,
                        ImageOrientation = row.AgentImageOrientation,
                        MdEngine = row.AgentMdEngine,
                        XlsxOptionsJson = row.AgentXlsxOptionsJson,
                        PptOptionsJson = row.AgentPptOptionsJson,
                        BlankTailExclude = row.BlankTailExclude,
                        BundleId = row.BundleId,
                        RemedyPending = row.RemedyPending,
                        PageCount = row.PageCount,
                        LandscapePages = row.LandscapePages.ToList(),
                    });
                }

                state.Tabs.Add(savedTab);
            }

            WorkspaceStateStore.Save(SprintDataDirectory, state);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }
        finally
        {
            SyncStackListButton();
        }
    }

    /// <summary>启动时从 workspace_state.json 恢复未完成标签页与顶栏/底栏开关状态（丢失的文件自动跳过）。</summary>
    internal bool RestoreWorkspaceState()
    {
        var state = WorkspaceStateStore.Load(SprintDataDirectory);
        if (state is null) return false;

        if (!string.IsNullOrWhiteSpace(state.SelectedPrinter) && PrinterBox is not null)
        {
            for (var i = 0; i < PrinterBox.Items.Count; i++)
            {
                if (PrinterBox.Items[i] is string s && string.Equals(s, state.SelectedPrinter, StringComparison.OrdinalIgnoreCase))
                {
                    _loadingPrinters = true;
                    try { PrinterBox.SelectedIndex = i; }
                    finally { _loadingPrinters = false; }
                    break;
                }
            }
        }

        if (DpiBox is not null)
        {
            SelectComboByTag(DpiBox, Math.Max(0, state.GlobalDpi).ToString(CultureInfo.InvariantCulture));
            UpdateGlobalDpiFromCombo();
        }

        if (AutoPopupPrintListCheck is not null) AutoPopupPrintListCheck.IsChecked = state.AutoPopupPrintList;
        UpdatePrinterDependentUi();
        if (StackModeCheck is not null && StackModeCheck.Visibility == Visibility.Visible)
        {
            StackModeCheck.IsChecked = state.StackMode;
        }

        if (state.Tabs.Count == 0) return true;
        var pptDefaults = ReadDefaultTaskOptions();
        var restoredTabs = new List<MainTab>();
        foreach (var savedTab in state.Tabs)
        {
            var tab = new MainTab
            {
                TabId = restoredTabs.Count + 1,
                Title = savedTab.Title,
                OrderNumber = savedTab.OrderNumber,
                IsOrderReserved = savedTab.IsOrderReserved,
                OwnerName = savedTab.OwnerName,
                IsAdminPrint = savedTab.IsAdminPrint,
                DeliveryEnabled = savedTab.DeliveryEnabled,
                DeliveryLocation = string.IsNullOrWhiteSpace(savedTab.DeliveryLocation) ? _defaultDeliveryLocation : savedTab.DeliveryLocation,
                Urgency = string.IsNullOrWhiteSpace(savedTab.Urgency) ? "低" : savedTab.Urgency,
                CoverPageEnabled = savedTab.CoverPageEnabled,
                Remark = savedTab.Remark,
            };
            foreach (var f in savedTab.Files)
            {
                var checkPath = !string.IsNullOrWhiteSpace(f.StagedPath) && File.Exists(f.StagedPath) ? f.StagedPath : f.Path;
                if (string.IsNullOrWhiteSpace(checkPath) || !File.Exists(checkPath)) continue;
                var row = new FileRow(f.Path, checkPath)
                {
                    CopiesText = string.IsNullOrWhiteSpace(f.CopiesText) ? "1" : f.CopiesText,
                    AgentDuplex = string.IsNullOrWhiteSpace(f.Duplex) ? "off" : f.Duplex,
                    AgentDuplexMode = f.DuplexMode ?? "",
                    PageRange = f.PageRange ?? "",
                    SimplexPages = f.SimplexPages ?? "",
                    ColorMode = ColorModes.Normalize(f.ColorMode),
                    PagesPerSheet = f.PagesPerSheet,
                    Collate = f.Collate,
                    AgentEngine = f.Engine ?? "",
                    AgentDpi = f.Dpi,
                    AgentImageOrientation = string.IsNullOrWhiteSpace(f.ImageOrientation) ? "auto" : f.ImageOrientation,
                    AgentMdEngine = f.MdEngine ?? "",
                    AgentXlsxOptionsJson = string.IsNullOrWhiteSpace(f.XlsxOptionsJson) ? "{}" : f.XlsxOptionsJson,
                    AgentPptOptionsJson = string.IsNullOrWhiteSpace(f.PptOptionsJson) ? "{}" : f.PptOptionsJson,
                    BlankTailExclude = f.BlankTailExclude,
                    BundleId = f.BundleId ?? "",
                    RemedyPending = f.RemedyPending ?? "",
                };
                if (f.PageCount is int pc && pc > 0) row.ApplyInspect(pc, f.LandscapePages);
                ApplyRowPrices(row);
                if (row.IsPresentation) InitializePptRowState(row, pptDefaults);
                tab.Files.Add(row);
            }

            restoredTabs.Add(tab);
        }

        if (restoredTabs.Count == 0) return true;
        _tabs.Clear();
        foreach (var tab in restoredTabs) _tabs.Add(tab);
        _nextTabId = _tabs.Count + 1;
        AttachTab(_tabs[Math.Clamp(state.ActiveTabIndex, 0, _tabs.Count - 1)]);
        PushLog($"工作区已恢复：{_tabs.Count} 个未完成标签页（共 {_tabs.Sum(t => t.Files.Count)} 个文件）。");
        return true;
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

        if (tab.IsOrderReserved && !tab.IsFrozen) _ = AbandonTabReservedOrderAsync(tab);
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
        tab.OwnerAutoAssigned = true;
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
        _ = SyncCloudModeAsync(report: true);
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
            NotesBox.Text = tab.Remark;
        }
        finally
        {
            _syncingTabUi = false;
        }

        SyncOwnerComboForActiveTab();
        ApplyTabEditability();
        UpdateTabChrome();
        UpdateRowSelectionUi();
        RefreshTotals();
    }

    private void ApplyTabEditability()
    {
        var editable = !_activeTab.IsFrozen;
        var isCloudOrder = IsTabFromCloud(_activeTab);
        var orderMetaEditable = editable && !isCloudOrder;
        DeliveryBox.IsEnabled = orderMetaEditable;
        DeliveryLocationBox.IsEnabled = orderMetaEditable && _activeTab.DeliveryEnabled;
        UrgencyBox.IsEnabled = orderMetaEditable;
        CoverPageBox.IsEnabled = orderMetaEditable;
        AdminPrintCheck.IsEnabled = orderMetaEditable && _cloudMembers.Count > 0;
        OwnerCombo.IsEnabled = orderMetaEditable;
        NotesBox.IsEnabled = orderMetaEditable;
        PrintButton.IsEnabled = editable;
        if (ClearButton is not null) ClearButton.IsEnabled = editable;
        if (AddFilesButton is not null) AddFilesButton.IsEnabled = editable;
        if (SimplexFirstButton is not null) SimplexFirstButton.IsEnabled = editable;
        if (FileList is not null) FileList.AllowDrop = editable;
        EditGroup.IsEnabled = editable && FileList is not null && FileList.SelectedItems.Count > 0;
    }

    private void UpdateTabChrome()
    {
        if (_activeTab is null) return;
        // 对齐 Python：工具条中间是固定 36px 的页号「数字」；完整标题在上一行左侧状态徽标里。
        TabSwitchButton.Content = (_tabs.IndexOf(_activeTab) + 1).ToString(CultureInfo.InvariantCulture);
        TabBadgeText.Text = _activeTab.IsFrozen ? "已锁": "";
        TabBadgeText.ToolTip = _activeTab.IsFrozen ? "已完成并冻结为只读": "正在编辑（打印完成后冻结为只读）";
        var hasFirstAdded = _activeTab.FirstAddedAt != default;
        TabFirstAddedText.Text = $"首次添加：{(hasFirstAdded ? _activeTab.FirstAddedAt.ToString("yyyy-MM-dd HH:mm:ss") : "—")}";
        TabFirstAddedText.IsEnabled = hasFirstAdded;
        TabFirstAddedText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            hasFirstAdded ? "SubtleForegroundBrush" : "DisabledForegroundBrush");
        var startedAt = _activeTab.PrintStartedAt;
        TabStartedText.Text = $"打印发起：{(startedAt is DateTime started ? started.ToString("yyyy-MM-dd HH:mm:ss") : "—")}";
        TabStartedText.IsEnabled = startedAt is not null;
        TabStartedText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            startedAt is not null ? "SubtleForegroundBrush" : "DisabledForegroundBrush");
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
            var answer = AppMessageBox.Show(this, $"当前标签页还有 {_activeTab.Files.Count} 个文件，关闭将丢弃它们。确定关闭吗？", "关闭标签页", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        var index = _tabs.IndexOf(_activeTab);
        var closing = _activeTab;
        closing.Files.CollectionChanged -= OnActiveFilesChanged;
        closing.PropertyChanged -= OnActiveTabPropertyChanged;
        foreach (var row in closing.Files) _rowCloudTasks.Remove(row);
        if (closing.IsOrderReserved && !closing.IsFrozen) _ = AbandonTabReservedOrderAsync(closing);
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
            else if (ReferenceEquals(row, FileList.SelectedItem)
                && e.PropertyName is nameof(FileRow.CopiesText) or nameof(FileRow.PageCount) or nameof(FileRow.PageRange)
                    or nameof(FileRow.PagesPerSheet) or nameof(FileRow.Collate) or nameof(FileRow.ColorMode)
                    or nameof(FileRow.SimplexPages))
            {
                UpdateRowDependentControls();
                UpdateColorHintForSelection();
            }
            else if (ReferenceEquals(row, FileList.SelectedItem)
                && e.PropertyName is nameof(FileRow.PptPendingReconvert) or nameof(FileRow.AgentPptOptionsJson))
            {
                UpdatePptHintForSelection();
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
                SetClearButtonVisual(undoState: false);
                timer.Stop();
            }
            else
            {
                SetClearButtonVisual(undoState: true, $"{Math.Ceiling(remaining.TotalSeconds):0}s");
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

    private void ApplyRowPrices(FileRow row) =>
        row.SetPrices(_simplexPrice, _duplexPrice, _colorSimplexPrice, _colorDuplexPrice);

    private void LoadPricesFromConfig()
    {
        try
        {
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var document = PrintConfigStore.Read(configPath);
            var prices = PrintConfigPrices.ReadPrices(configPath);
            _simplexPrice = Math.Max(0m, prices.Simplex);
            _duplexPrice = Math.Max(0m, prices.Duplex);
            _colorSimplexPrice = Math.Max(0m, prices.ColorSimplex);
            _colorDuplexPrice = Math.Max(0m, prices.ColorDuplex);
            _coverPagePrice = Math.Max(0m, ReadDecimal(document.Root, "cover_page_price", 0.10m));
            _urgencyPrices.Clear();
            if (document.Root["urgency_prices"] is JsonObject urgency)
            {
                foreach (var pair in urgency)
                {
                    if (pair.Value is JsonValue v && v.TryGetValue<double>(out var d)) _urgencyPrices[pair.Key] = (decimal)d;
                }
            }

            // 若已启用云端且存在定价缓存，优先应用缓存定价（对齐 Python pricing_cache.json 兜底）。
            var cloudEnabled = document.Root["cloud_enabled"] is JsonValue ce && ce.TryGetValue<bool>(out var ceOn) && ceOn;
            if (cloudEnabled)
            {
                var cached = new CloudPricingCache(SprintDataDirectory).Load();
                if (cached is not null)
                {
                    ApplyCloudPricingJson(cached, refreshUi: false);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        LoadDeliveryOptionsFromConfig();
        SyncScalePanelFromConfig();
        UpdateUnitPriceLabels();
        foreach (var row in _tabs.SelectMany(t => t.Files)) ApplyRowPrices(row);
    }

    internal void ApplyCloudPricingJson(JsonObject pricing, bool refreshUi = true)
    {
        if (pricing is null) return;
        var sp = ReadDecimal(pricing, "simplex_price", _simplexPrice);
        var dp = ReadDecimal(pricing, "duplex_price", _duplexPrice);
        var csp = ReadDecimal(pricing, "color_simplex_price", _colorSimplexPrice);
        var cdp = ReadDecimal(pricing, "color_duplex_price", _colorDuplexPrice);
        var cp = ReadDecimal(pricing, "cover_page_price", _coverPagePrice);
        if (sp > 0) _simplexPrice = sp;
        if (dp > 0) _duplexPrice = dp;
        if (csp > 0) _colorSimplexPrice = csp;
        if (cdp > 0) _colorDuplexPrice = cdp;
        if (cp >= 0) _coverPagePrice = cp;

        if (pricing["urgency_prices"] is JsonObject urgency && urgency.Count > 0)
        {
            _urgencyPrices.Clear();
            foreach (var pair in urgency)
            {
                if (pair.Value is JsonValue v && v.TryGetValue<double>(out var d)) _urgencyPrices[pair.Key] = (decimal)d;
            }
        }

        if (pricing["delivery_percentages"] is JsonObject deliv && deliv.Count > 0)
        {
            _deliveryPercentages.Clear();
            foreach (var pair in deliv)
            {
                if (pair.Value is JsonValue v && v.TryGetValue<double>(out var d)) _deliveryPercentages[pair.Key] = (decimal)d;
            }
        }

        if (refreshUi)
        {
            UpdateUnitPriceLabels();
            foreach (var row in _tabs.SelectMany(t => t.Files)) ApplyRowPrices(row);
            RefreshTotals();
        }
    }

    private void UpdateUnitPriceLabels()
    {
        if (PriceInfoText is not null)
        {
            PriceInfoText.Text = string.Create(CultureInfo.InvariantCulture,
                $"单面：{_simplexPrice:0.00} 双面：{_duplexPrice:0.00}　彩色：{_colorSimplexPrice:0.00}/{_colorDuplexPrice:0.00} 元/张");
            PriceInfoText.ToolTip = string.Create(CultureInfo.InvariantCulture,
                $"来自 print_config.json：simplex_price={_simplexPrice:0.00}、duplex_price={_duplexPrice:0.00}、color_simplex_price={_colorSimplexPrice:0.00}、color_duplex_price={_colorDuplexPrice:0.00}");
        }
    }

    private void RefreshTotals()
    {
        if (_inRefreshTotals || _activeTab is null) return;
        _inRefreshTotals = true;
        try
        {
            var tab = _activeTab;
            foreach (var row in _tabs.SelectMany(t => t.Files)) ApplyRowPrices(row);
            var (total, _, urgencyExtra, coverExtra, deliveryExtra, deliveryPercent, sheets, blanks) = ComputeTabTotal(tab);
            var detail = new StringBuilder();
            var orderMetaEditable = !tab.IsFrozen && !IsTabFromCloud(tab);
            var deliveryLabelEnabled = orderMetaEditable && tab.DeliveryEnabled;
            DeliveryLocationBox.IsEnabled = deliveryLabelEnabled;
            DeliveryLocationLabel.IsEnabled = deliveryLabelEnabled;
            DeliveryPercentText.IsEnabled = deliveryLabelEnabled;
            DeliveryPercentText.Text = $"{deliveryPercent:0}%";
            DeliveryPercentText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                deliveryLabelEnabled ? "ReadonlyValueForegroundBrush" : "DisabledForegroundBrush");

            UpdateUnitPriceLabels();
            PaperSummaryText.Text = $"耗纸: {sheets}张; 预估时间: {sheets * 4 / 60}分{sheets * 4 % 60}秒";
            // 对齐 Python _print_estimate_label：没有文件时整块隐藏（否则 0 张占位把合计/复制推挤，展开复制明细会溢出）。
            PaperSummaryText.Visibility = tab.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TotalCostText.Text = $"合计：¥{total:0.00}";
            var rate = sheets > 0 ? 100.0 * blanks / sheets : 0.0;
            BlankRateText.Text = $"空白页率 {rate:0}%（{sheets} 张里 {blanks} 张背面空）";
            // 与 Python 一致：没有空白背面就整块隐藏；否则空列表也常驻一条 0%，会把「单面文件优先打印」推远。
            BlankRateText.Visibility = blanks > 0 && sheets > 0 ? Visibility.Visible : Visibility.Collapsed;
            var urgencyEnabled = tab.Urgency != "低" && urgencyExtra > 0;
            UrgencyPriceText.Text = $"{urgencyExtra:0.00} 元";
            UrgencyPriceText.IsEnabled = urgencyEnabled;
            UrgencyPriceText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                urgencyEnabled ? "ReadonlyValueForegroundBrush" : "DisabledForegroundBrush");
            var coverEnabled = tab.CoverPageEnabled;
            CoverPriceText.Text = $"{coverExtra:0.00} 元";
            CoverPriceText.IsEnabled = coverEnabled;
            CoverPriceText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                coverEnabled ? "ReadonlyValueForegroundBrush" : "DisabledForegroundBrush");

            detail.Append($"计费明细（{DateTime.Now:HH:mm:ss}）：页数未确认的文件不参与合计");
            foreach (var row in tab.Files)
            {
                detail.AppendLine();
                var nupText = row.EffectivePagesPerSheet > 1 ? $" / {row.PagesPerSheetDisplay}" : "";
                var collateText = row.CollateUsable && !row.EffectiveCollate ? " / 非对照" : "";
                detail.Append($"· {row.Label}：{row.CostText}（{row.Copies ?? 1} 份 / {row.DuplexDisplay} / {row.ColorModeDisplay} / 范围 {row.RangeDisplay}{nupText}{collateText}）");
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
            // 页数未确认时禁用复制价格/计费明细，并把拦截原因放进 tooltip（新参数仍走同一计价/守卫）。
            var priceBlocked = PriceCopyBlockMessage("复制价格", tab.Files);
            var detailBlocked = PriceCopyBlockMessage("复制计费明细", tab.Files);
            CopyPriceButton.ToolTip = priceBlocked.Length > 0 ? priceBlocked
                : total <= 0m ? "当前合计金额为 ¥0.00，不允许复制"
                : "复制当前订单合计金额（页数未确认或合计为 ¥0.00 时禁止复制）";
            CopyPriceButton.IsEnabled = priceBlocked.Length == 0 && total > 0m && _copyPriceFeedbackTimer?.IsEnabled != true;
            CopyDetailButton.ToolTip = detailBlocked.Length > 0 ? detailBlocked : "复制当前展开的计费明细到剪贴板（含订单号；无成员时禁止）";
            CopyDetailButton.IsEnabled = detailBlocked.Length == 0 && _copyDetailFeedbackTimer?.IsEnabled != true;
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

    private async void OnCopyPriceClick(object sender, RoutedEventArgs e)
    {
        var summary = ComputeTabTotal(_activeTab);
        if (summary.Total <= 0m)
        {
            StatusBlock.Text = "当前合计金额为 ¥0.00，不允许复制。";
            PushLog("复制价格被拦截：当前合计金额为 ¥0.00，不允许复制。");
            return;
        }

        var blocked = PriceCopyBlockMessage("复制价格", _activeTab.Files);
        if (blocked.Length == 0) blocked = ValidateMemberGate(_activeTab, "复制价格");
        if (blocked.Length > 0)
        {
            StatusBlock.Text = blocked;
            PushLog("复制价格被拦截：" + blocked);
            AppMessageBox.Show(this, blocked, "复制价格", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var orderNumber = await EnsureTabOrderNumberAsync(_activeTab).ConfigureAwait(true);
        var copyText = string.IsNullOrWhiteSpace(orderNumber)
            ? $"¥{summary.Total:0.00}"
            : $"订单号：{orderNumber}\n合计：¥{summary.Total:0.00}";
        try
        {
            Clipboard.SetText(copyText);
            StatusBlock.Text = $"已复制合计金额：¥{summary.Total:0.00}（{orderNumber}）";
            PushLog($"已复制合计：¥{summary.Total:0.00}（订单号：{orderNumber}）");
            SetButtonGlyph(CopyPriceIcon, CopyPriceText, "IconCheck", "已复制", "IconSuccessBrush");
            CopyPriceButton.IsEnabled = false;
            _copyPriceFeedbackTimer?.Stop();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _copyPriceFeedbackTimer = timer;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                SetButtonGlyph(CopyPriceIcon, CopyPriceText, "IconCopy", "复制");
                CopyPriceButton.IsEnabled = _activeTab is not null
                    && PriceCopyBlockMessage("复制价格", _activeTab.Files).Length == 0
                    && ComputeTabTotal(_activeTab).Total > 0m;
            };
            timer.Start();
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
        DetailToggleIcon.Data = (Geometry)FindResource(show ? "IconDetailUp" : "IconDetailDown");
        DetailToggleButton.ToolTip = show ? "隐藏计费明细": "展开计费明细";
        if (show) RefreshTotals();
    }

    private System.Windows.Threading.DispatcherTimer? _copyDetailFeedbackTimer;

    /// <summary>「复制计费明细」按钮：沿用 Ctrl+Shift+C 同一复制/拦截口径，成功后按钮短暂显示「已复制」并禁用 5 秒（对齐 Python）。</summary>
    private async void OnCopyDetailClick(object sender, RoutedEventArgs e)
    {
        var ok = await CopyPriceDetailToClipboardAsync().ConfigureAwait(true);
        if (!ok) return;
        SetButtonGlyph(CopyDetailIcon, CopyDetailText, "IconCheck", "已复制", "IconSuccessBrush");
        CopyDetailButton.IsEnabled = false;
        _copyDetailFeedbackTimer?.Stop();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _copyDetailFeedbackTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            SetButtonGlyph(CopyDetailIcon, CopyDetailText, "IconCopy", "复制计费明细");
            CopyDetailButton.IsEnabled = _activeTab is not null && PriceCopyBlockMessage("复制计费明细", _activeTab.Files).Length == 0;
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
            _activeTab.OwnerAutoAssigned = false;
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
            PptLayoutGroup.Visibility = Visibility.Collapsed;
            SimplexPagesRow.Visibility = Visibility.Collapsed;
            _syncingRowUi = true;
            try
            {
                // 未选中任务：下拉回到可见的默认展示（整组已禁用，呈灰色默认值而不是空白）。
                SelectComboByTag(RowDuplexCombo, "on");
                SelectComboByTag(RowDuplexModeCombo, "");
                SyncRowEngineCombo(selected, editable);
                SelectComboByTag(RowDpiCombo, "0");
                SelectComboByTag(RowImageOrientationCombo, "auto");
                SelectComboByTag(RowColorModeCombo, ColorModes.Default);
                SelectComboByTag(RowPagesPerSheetCombo, "1");
                SelectComboByTag(RowCollateCombo, "true");
                SimplexEnabledCheck.IsChecked = false;
            }
            finally
            {
                _syncingRowUi = false;
            }

            UpdateScaleRowUsable(selected, editable);
            UpdateDuplexHintForSelection();
            UpdateRowDependentControls();
            UpdateColorHintForSelection();
            UpdatePptControlsState();
            return;
        }

        var first = selected[0];
        var showPpt = selected.Any(r => r.IsPresentation);
        PptLayoutGroup.Visibility = showPpt ? Visibility.Visible : Visibility.Collapsed;
        DefaultTaskOptions? pptDefaults = showPpt ? ReadDefaultTaskOptions() : null;
        _syncingRowUi = true;
        try
        {
            SelectComboByTag(RowDuplexCombo, first.AgentDuplex == "on"? "on": "off");
            SelectComboByTag(RowDuplexModeCombo, first.AgentDuplexMode);
            SelectComboByTag(RowImageOrientationCombo, string.IsNullOrEmpty(first.AgentImageOrientation) ? "auto": first.AgentImageOrientation);
            SelectComboByTag(RowDpiCombo, Math.Max(0, first.AgentDpi).ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(RowColorModeCombo, first.EffectiveColorMode);
            SelectComboByTag(RowPagesPerSheetCombo, first.EffectivePagesPerSheet.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(RowCollateCombo, first.EffectiveCollate ? "true" : "false");
            var nupBlocksSimplex = selected.Any(r => r.EffectivePagesPerSheet > 1);
            SimplexEnabledCheck.IsChecked = !nupBlocksSimplex && first.SimplexPages.Length > 0;
            SimplexPagesRow.Visibility = nupBlocksSimplex || SimplexEnabledCheck.IsChecked == true
                ? Visibility.Visible
                : Visibility.Collapsed;
            SyncRowEngineCombo(selected, editable);
            if (showPpt)
            {
                var pptRows = selected.Where(r => r.IsPresentation).ToList();
                foreach (var row in pptRows) row.PptDefaults = pptDefaults;
                var defaults = pptDefaults ?? DefaultTaskOptions.Default;
                var effectiveJson = PptTaskOptions.Resolve(defaults, pptRows[0].AgentPptOptionsJson)
                    ?? PptTaskOptions.Defaults(defaults);
                var opts = PptOptions.FromJson(effectiveJson) ?? PptLayoutOptions.Default;
                var panelLayout = opts.Layout is PptOptions.LayoutSlides or PptOptions.LayoutHandouts
                    ? PptOptions.LayoutSlides
                    : opts.Layout;
                var shownSpp = opts.Layout == PptOptions.LayoutSlides ? 1 : opts.SlidesPerPage;
                SelectComboByTag(PptLayoutCombo, panelLayout);
                SelectComboByTag(PptSlidesPerPageCombo, shownSpp.ToString(CultureInfo.InvariantCulture));
                SelectComboByTag(PptOrderCombo, opts.HandoutOrder);
                SelectComboByTag(PptOrientationCombo, opts.HandoutOrientation);
                PptFrameSlidesCheck.IsChecked = opts.FrameSlides;
                PptPrintHiddenCheck.IsChecked = opts.PrintHidden;
            }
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
        UpdateRowDependentControls();
        UpdateColorHintForSelection();
        UpdatePptControlsState();
        UpdatePptHintForSelection(selected);
    }

    /// <summary>
    /// 选中行的动态可用性：N-up（仅适用格式）、多份对照（份数 &gt; 1 且物理页数不是 1）、
    /// 封面单独打印（N-up &gt; 1 时强制停用并清空单面页，恢复 1 时不自动勾回）。灰控件不回写。
    /// </summary>
    private void UpdateRowDependentControls()
    {
        if (RowPagesPerSheetCombo is null || RowCollateCombo is null || SimplexEnabledCheck is null) return;
        var selected = SelectedRows();
        var editable = _activeTab is not null && !_activeTab.IsFrozen && selected.Count > 0;

        var nupUsable = editable && selected.All(r => r.NupApplies);
        _nupRowUsable = nupUsable;
        RowPagesPerSheetCombo.IsEnabled = nupUsable;
        PagesPerSheetLabel.IsEnabled = nupUsable;
        if (!nupUsable)
        {
            var reason = selected.Count == 0
                ? "每版合并打印页数（仅 PDF / Word 系 / 纯文本支持）"
                : "当前选中的文件格式不支持每版多页（仅 PDF / Word / 纯文本支持）；已强制每版 1 页";
            RowPagesPerSheetCombo.ToolTip = reason;
            PagesPerSheetLabel.ToolTip = reason;
        }
        else
        {
            const string tip = "每版合并打印页数（仅 PDF / Word 系 / 纯文本支持）；每版大于 1 页时自动停用封面单独打印。";
            RowPagesPerSheetCombo.ToolTip = tip;
            PagesPerSheetLabel.ToolTip = tip;
        }

        var collateUsable = editable && selected.All(r => r.CollateUsable);
        _collateRowUsable = collateUsable;
        RowCollateCombo.IsEnabled = collateUsable;
        CollateLabel.IsEnabled = collateUsable;
        if (!collateUsable)
        {
            var reason = "多份对照仅在份数 > 1 且物理页数 > 1 时可用；当前已强制按对照。";
            RowCollateCombo.ToolTip = reason;
            CollateLabel.ToolTip = reason;
            if (ComboTag(RowCollateCombo) != "true")
            {
                _syncingRowUi = true;
                try
                {
                    SelectComboByTag(RowCollateCombo, "true");
                }
                finally
                {
                    _syncingRowUi = false;
                }
            }
        }
        else
        {
            const string tip = "打印多份且超过 1 版时的出纸顺序：对照 = 逐份成套（1,2,3 1,2,3）；非对照 = 逐页连续（1,1,1 2,2,2）。";
            RowCollateCombo.ToolTip = tip;
            CollateLabel.ToolTip = tip;
            // 重新启用时回显选中行的真实对照偏好（禁用期间显示的是强制「对照」）。
            if (selected.Count > 0)
            {
                var wanted = selected[0].EffectiveCollate ? "true" : "false";
                if (ComboTag(RowCollateCombo) != wanted)
                {
                    _syncingRowUi = true;
                    try
                    {
                        SelectComboByTag(RowCollateCombo, wanted);
                    }
                    finally
                    {
                        _syncingRowUi = false;
                    }
                }
            }
        }

        if (selected.Count == 0)
        {
            SimplexEnabledCheck.IsEnabled = false;
            SimplexPagesRow.IsEnabled = false;
            SimplexPagesRow.Visibility = Visibility.Collapsed;
            return;
        }

        var nupBlocksSimplex = selected.Any(r => r.EffectivePagesPerSheet > 1);
        SimplexEnabledCheck.IsEnabled = editable && !nupBlocksSimplex;
        SimplexEnabledCheck.ToolTip = nupBlocksSimplex
            ? "每版多页（N-up）大于 1 时封面单独打印不适用，已自动取消并清空单面页；恢复每版 1 页后可重新勾选。"
            : "勾上后，下面填写的页每页各占一张纸、背面留空（按单面纸计费），其余页照旧两页一张；默认预填第 1 页；整单由程序分两趟打印。";
        if (nupBlocksSimplex)
        {
            if (SimplexEnabledCheck.IsChecked == true)
            {
                _syncingRowUi = true;
                try
                {
                    SimplexEnabledCheck.IsChecked = false;
                }
                finally
                {
                    _syncingRowUi = false;
                }
            }

            // 整体灰显：单面页行保持可见但禁用，输入框/按钮/占位提示随 IsEnabled 灰阶。
            SimplexPagesRow.Visibility = Visibility.Visible;
            SimplexPagesRow.IsEnabled = false;
        }
        else
        {
            SimplexPagesRow.IsEnabled = editable;
            SimplexPagesRow.Visibility = SimplexEnabledCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>当前选中的颜色为彩色且当前队列（档案或探测）明确不支持彩色时，显示友好提示（不拦下单/计费）。</summary>
    private void UpdateColorHintForSelection()
    {
        if (ColorModeHintText is null || RowColorModeCombo is null) return;
        var selected = SelectedRows();
        var mode = selected.Count > 0 ? selected[0].EffectiveColorMode : ComboTag(RowColorModeCombo);
        if (selected.Count == 0 || mode != ColorModes.Color)
        {
            ColorModeHintText.Text = "";
            ColorModeHintText.Visibility = Visibility.Collapsed;
            return;
        }

        var printer = ResolveActivePrinterName();
        bool? supports = ReadPrinterProfile(printer)?.SupportsColor;
        if (supports is null && printer.Length > 0)
        {
            if (!_printerColorCaps.TryGetValue(printer, out supports))
            {
                supports = PrinterColorProbe.Probe(printer);
                _printerColorCaps[printer] = supports;
            }
        }

        var blocked = supports == false;
        ColorModeHintText.Text = blocked ? "当前打印机为黑白机，彩色按彩色计价，将自动以灰度平滑出纸" : "";
        ColorModeHintText.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
    }

    // ============================================================
    // M3：演示文稿版式面板 / PPT 引擎下拉 / 待应用闸门
    // ============================================================

    private static readonly (string Content, string Tag)[] BaseRowEngineItems =
    {
        ("自动", ""),
        ("Word / WPS（COM）", "word"),
        ("LibreOffice", "libreoffice"),
        ("wkhtmltopdf", "wkhtmltopdf"),
        ("浏览器（无头）", "browser"),
        ("pandoc", "pandoc"),
    };

    private static readonly (string Content, string Tag)[] PptRowEngineItems =
    {
        ("PowerPoint", PptOptions.EnginePowerPoint),
        ("WPS 演示", PptOptions.EngineWps),
        ("LibreOffice", PptOptions.EngineLibreOffice),
    };

    private string _engineComboKind = "";

    /// <summary>测试可注入的演示文稿引擎可用性（默认 PptPrinter.GetAvailability；不会启动 Office）。</summary>
    internal Func<PptEngineAvailability>? PptAvailabilityProvider { get; set; }

    /// <summary>测试可注入的作者引擎解析（默认 PptPrinter.AuthorEngine）。</summary>
    internal Func<string, string>? PptAuthorEngineProvider { get; set; }

    private PptEngineAvailability ResolvePptAvailability()
    {
        try
        {
            return PptAvailabilityProvider?.Invoke() ?? PptPrinter.GetAvailability();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new PptEngineAvailability(false, false, false);
        }
    }

    private string ResolvePptAuthorEngine(string path)
    {
        try
        {
            return (PptAuthorEngineProvider is not null ? PptAuthorEngineProvider(path) : PptPrinter.AuthorEngine(path)) ?? "";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return "";
        }
    }

    private static bool IsPptEngineAllowedForPath(string engine, string path)
    {
        if (engine is not (PptOptions.EnginePowerPoint or PptOptions.EngineWps or PptOptions.EngineLibreOffice))
        {
            return false;
        }

        return !(string.Equals(System.IO.Path.GetExtension(path ?? ""), ".dps", StringComparison.OrdinalIgnoreCase)
                 && engine == PptOptions.EnginePowerPoint);
    }

    /// <summary>
    /// 演示文稿默认显示引擎：row.AgentEngine（有效且可用）→ 作者引擎（可用）→ 首个可用引擎；
    /// 全部不可用时仍返回一个合法标签（.dps → WPS 演示），让面板/提示继续可见，重转/打印按正常失败处理。
    /// </summary>
    private string ResolvePptDisplayEngine(FileRow row, PptEngineAvailability availability)
    {
        var own = (row.AgentEngine ?? "").Trim().ToLowerInvariant();
        if (own == "pp") own = PptOptions.EnginePowerPoint;
        if (IsPptEngineAllowedForPath(own, row.Path) && availability.IsAvailable(own)) return own;

        var author = ResolvePptAuthorEngine(row.Path).Trim().ToLowerInvariant();
        if (IsPptEngineAllowedForPath(author, row.Path) && availability.IsAvailable(author)) return author;

        foreach (var engine in new[] { PptOptions.EnginePowerPoint, PptOptions.EngineWps, PptOptions.EngineLibreOffice })
        {
            if (IsPptEngineAllowedForPath(engine, row.Path) && availability.IsAvailable(engine)) return engine;
        }

        if (IsPptEngineAllowedForPath(own, row.Path)) return own;
        return string.Equals(System.IO.Path.GetExtension(row.Path), ".dps", StringComparison.OrdinalIgnoreCase)
            ? PptOptions.EngineWps
            : PptOptions.EnginePowerPoint;
    }

    /// <summary>新加入 / 恢复 / 云任务 / Agent 同步的演示文稿行：置全局默认快照、解析默认引擎，并把已应用签名置为当前。</summary>
    private void InitializePptRowState(FileRow row, DefaultTaskOptions? defaults = null)
    {
        if (!row.IsPresentation) return;
        var snapshot = defaults ?? ReadDefaultTaskOptions();
        row.PptDefaults = snapshot;
        var engine = ResolvePptDisplayEngine(row, ResolvePptAvailability());
        row.PptEngine = engine;
        row.MarkPptApplied(row.PptEffectiveSignature, engine);
    }

    /// <summary>转换成功：以当前有效版式签名/引擎清 pending（失败不调用）。</summary>
    private void MarkPptAppliedAfterConversion(FileRow row)
    {
        if (!row.IsPresentation) return;
        var defaults = ReadDefaultTaskOptions();
        row.PptDefaults = defaults;
        row.MarkPptApplied(row.PptEffectiveSignature, row.PptEngine);
    }

    private void RestoreBaseEngineItems()
    {
        if (RowEngineCombo is null) return;
        var alreadyBase = RowEngineCombo.Items.Count == BaseRowEngineItems.Length;
        if (alreadyBase)
        {
            for (var i = 0; i < BaseRowEngineItems.Length; i++)
            {
                if (RowEngineCombo.Items[i] is not ComboBoxItem item
                    || !string.Equals(item.Tag as string ?? "", BaseRowEngineItems[i].Tag, StringComparison.Ordinal)
                    || !string.Equals(item.Content as string ?? "", BaseRowEngineItems[i].Content, StringComparison.Ordinal))
                {
                    alreadyBase = false;
                    break;
                }
            }
        }

        if (alreadyBase) return;
        RowEngineCombo.Items.Clear();
        foreach (var (content, tag) in BaseRowEngineItems)
        {
            RowEngineCombo.Items.Add(new ComboBoxItem { Content = content, Tag = tag });
        }
    }

    /// <summary>按选区刷新引擎下拉：纯演示文稿 → PowerPoint/WPS 演示/LibreOffice（不可用灰显）；其它 → 原有 Word/Markdown 项。</summary>
    private void SyncRowEngineCombo(IReadOnlyList<FileRow> selected, bool editable)
    {
        if (RowEngineCombo is null) return;
        var pptOnly = selected.Count > 0 && selected.All(r => r.IsPresentation);
        if (pptOnly)
        {
            var availability = ResolvePptAvailability();
            var hasDps = selected.Any(r => string.Equals(System.IO.Path.GetExtension(r.Path), ".dps", StringComparison.OrdinalIgnoreCase));
            RowEngineCombo.Items.Clear();
            foreach (var (content, tag) in PptRowEngineItems)
            {
                var allowed = !(hasDps && tag == PptOptions.EnginePowerPoint);
                var available = availability.IsAvailable(tag);
                var item = new ComboBoxItem
                {
                    Content = content,
                    Tag = tag,
                    IsEnabled = allowed && available,
                };
                if (!allowed)
                {
                    item.ToolTip = "Microsoft PowerPoint 不支持 .dps 格式，请使用 WPS 演示或 LibreOffice";
                }
                else if (!available)
                {
                    item.ToolTip = $"{content} 未安装或不可用";
                }
                else
                {
                    item.ToolTip = $"使用 {content} 转换演示文稿";
                }

                RowEngineCombo.Items.Add(item);
            }

            _engineComboKind = "ppt";
            var resolved = ResolvePptDisplayEngine(selected[0], availability);
            foreach (var row in selected)
            {
                var engine = ReferenceEquals(row, selected[0]) ? resolved : ResolvePptDisplayEngine(row, availability);
                if (!string.Equals(row.PptEngine, engine, StringComparison.OrdinalIgnoreCase)) row.PptEngine = engine;
            }

            SelectComboByTag(RowEngineCombo, resolved);
            RowEngineCombo.IsEnabled = editable && selected.Count > 0;
            RowEngineCombo.ToolTip = "演示文稿转 PDF 使用的引擎（PowerPoint / WPS 演示 / LibreOffice；.dps 不支持 PowerPoint）";
            return;
        }

        _engineComboKind = "";
        RestoreBaseEngineItems();
        if (selected.Count == 0)
        {
            SelectComboByTag(RowEngineCombo, "");
        }
        else
        {
            SelectComboByTag(RowEngineCombo, selected[0].AgentEngine);
        }

        RowEngineCombo.IsEnabled = editable && selected.Count > 0;
        RowEngineCombo.ToolTip = "Office/Markdown 转 PDF 使用的引擎（PDF 原文件无需转换）";
    }

    private static void SetPptRowVisibilityAndEnabled(TextBlock label, ComboBox combo, bool visible, bool enabled)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        label.Visibility = visibility;
        combo.Visibility = visibility;
        label.IsEnabled = enabled;
        combo.IsEnabled = enabled;
    }

    /// <summary>按 Python _sync_ppt_controls：版式/每页张数联动显隐与启用，并同步禁用标签灰显。</summary>
    private void UpdatePptControlsState()
    {
        if (PptLayoutGroup is null || PptLayoutCombo is null) return;
        var selected = SelectedRows();
        var pptSelected = selected.Where(r => r.IsPresentation).ToList();
        var shown = PptLayoutGroup.Visibility == Visibility.Visible && pptSelected.Count > 0 && _activeTab is not null;
        var editable = shown && _activeTab is { IsFrozen: false };
        PptLayoutGroup.IsEnabled = editable;

        var panelLayout = ComboTag(PptLayoutCombo) is { Length: > 0 } layout ? layout : PptOptions.LayoutSlides;
        if (!int.TryParse(ComboTag(PptSlidesPerPageCombo), NumberStyles.Integer, CultureInfo.InvariantCulture, out var spp)
            || !PptOptions.SlidesPerPageChoices.Contains(spp))
        {
            spp = 1;
        }

        var isSlides = panelLayout == PptOptions.LayoutSlides;
        var showOrder = isSlides && spp is 4 or 6 or 9;
        var showOrientation = (isSlides && spp > 1) || panelLayout is PptOptions.LayoutNotes or PptOptions.LayoutOutline;
        var slideOptions = panelLayout is PptOptions.LayoutSlides or PptOptions.LayoutNotes;

        SetPptRowVisibilityAndEnabled(PptSlidesPerPageLabel, PptSlidesPerPageCombo, shown && isSlides, editable && isSlides);
        SetPptRowVisibilityAndEnabled(PptOrderLabel, PptOrderCombo, shown && showOrder, editable && showOrder);
        SetPptRowVisibilityAndEnabled(PptOrientationLabel, PptOrientationCombo, shown && showOrientation, editable && showOrientation);

        var checkVisibility = shown && slideOptions ? Visibility.Visible : Visibility.Collapsed;
        PptFrameSlidesCheck.Visibility = checkVisibility;
        PptFrameSlidesCheck.IsEnabled = editable && slideOptions;
        PptPrintHiddenCheck.Visibility = checkVisibility;
        PptPrintHiddenCheck.IsEnabled = editable && slideOptions;

        PptLayoutLabel.IsEnabled = editable;
        PptLayoutCombo.IsEnabled = editable;
        PptApplyButton.IsEnabled = editable;
        PptFollowDefaultButton.IsEnabled = editable;
        UpdatePptEngineHint(pptSelected);
    }

    private void UpdatePptHintForSelection(IReadOnlyList<FileRow>? selected = null)
    {
        if (PptHintText is null) return;
        selected ??= SelectedRows();
        var pending = selected.Where(r => r.IsPresentation && r.PptPendingReconvert).ToList();
        if (pending.Count == 0)
        {
            PptHintText.Text = "";
            PptHintText.Visibility = Visibility.Collapsed;
            return;
        }

        PptHintText.Text = "版式已修改，需点『应用并重新转换』后生效，当前不可直接打印";
        PptHintText.Visibility = Visibility.Visible;
    }

    private void UpdatePptEngineHint(IReadOnlyList<FileRow> selected)
    {
        if (PptEngineHintText is null) return;
        if (selected.Count == 0 || !selected.Any(r => r.IsPresentation))
        {
            PptEngineHintText.Text = "";
            return;
        }

        var availability = ResolvePptAvailability();
        var available = new List<string>();
        var missing = new List<string>();
        foreach (var (content, tag) in PptRowEngineItems)
        {
            if (availability.IsAvailable(tag)) available.Add(content);
            else missing.Add(content);
        }

        var hasDps = selected.Any(r => string.Equals(System.IO.Path.GetExtension(r.Path), ".dps", StringComparison.OrdinalIgnoreCase));
        if (available.Count == 0)
        {
            PptEngineHintText.Text = "警告：未检测到可用的演示文稿转换引擎（PowerPoint / WPS 演示 / LibreOffice 均不可用）；重新转换和打印会失败，请先安装其一。";
            return;
        }

        var text = "可用引擎：" + string.Join("、", available);
        if (missing.Count > 0) text += "；不可用：" + string.Join("、", missing);
        if (hasDps) text += "；.dps 不支持 PowerPoint";
        PptEngineHintText.Text = text;
    }

    private PptLayoutOptions ReadPptPanelOptions()
    {
        var panelLayout = ComboTag(PptLayoutCombo) is { Length: > 0 } layout ? layout : PptOptions.LayoutSlides;
        if (!int.TryParse(ComboTag(PptSlidesPerPageCombo), NumberStyles.Integer, CultureInfo.InvariantCulture, out var spp)
            || !PptOptions.SlidesPerPageChoices.Contains(spp))
        {
            spp = 1;
        }

        var resolvedLayout = panelLayout == PptOptions.LayoutSlides
            ? (spp == 1 ? PptOptions.LayoutSlides : PptOptions.LayoutHandouts)
            : panelLayout;
        return PptOptions.Normalize(new PptLayoutOptions
        {
            Layout = resolvedLayout,
            SlidesPerPage = spp,
            HandoutOrder = ComboTag(PptOrderCombo) is { Length: > 0 } order ? order : PptOptions.OrderHorizontal,
            HandoutOrientation = ComboTag(PptOrientationCombo) is { Length: > 0 } orientation ? orientation : PptOptions.OrientationAuto,
            FrameSlides = PptFrameSlidesCheck.IsChecked == true,
            PrintHidden = PptPrintHiddenCheck.IsChecked == true,
        });
    }

    private void OnPptComboChanged(object sender, SelectionChangedEventArgs e) => ApplyPptPanelEdits();

    private void OnPptOptionChanged(object sender, RoutedEventArgs e) => ApplyPptPanelEdits();

    /// <summary>控件值变化（非同步/非冻结）：完整六键 JSON 写入选中演示文稿行；不自动重转，仅重算 pending/提示。</summary>
    private void ApplyPptPanelEdits()
    {
        if (_syncingRowUi || _activeTab is null || _activeTab.IsFrozen) return;
        if (PptLayoutGroup is null || PptLayoutGroup.Visibility != Visibility.Visible) return;
        var selected = SelectedRows();
        var targets = selected.Where(r => r.IsPresentation).ToList();
        if (targets.Count == 0) return;

        UpdatePptControlsState();
        var options = ReadPptPanelOptions();
        var json = PptOptions.ToJson(options).ToJsonString();
        var defaults = ReadDefaultTaskOptions();
        foreach (var row in targets)
        {
            row.PptDefaults = defaults;
            row.AgentPptOptionsJson = json;
        }

        UpdatePptHintForSelection(selected);
    }

    private void OnPptFollowDefaultClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab is null) return;
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能修改演示文稿版式。";
            return;
        }

        var targets = SelectedRows().Where(r => r.IsPresentation).ToList();
        if (targets.Count == 0) return;
        var defaults = ReadDefaultTaskOptions();
        foreach (var row in targets)
        {
            row.PptDefaults = defaults;
            row.AgentPptOptionsJson = "{}";
        }

        UpdateRowSelectionUi();
        PushLog($"演示文稿版式：{targets.Count} 个文件已重置为跟随默认（尚未重新转换）。");
        StatusBlock.Text = "演示文稿版式已重置为跟随默认；需点『应用并重新转换』后生效。";
    }

    private async void OnApplyPptLayoutClick(object sender, RoutedEventArgs e) => await ApplyPptLayoutAsync().ConfigureAwait(true);

    internal async Task ApplyPptLayoutAsync()
    {
        if (_activeTab is null) return;
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能重新转换演示文稿。";
            PushLog("演示文稿版式：标签页已冻结，不能应用并重新转换。");
            return;
        }

        RefreshPptDefaultsSnapshot(Files);
        var selectedPpt = SelectedRows().Where(r => r.IsPresentation).ToList();
        var pendingPpt = Files.Where(r => r.IsPresentation && r.PptPendingReconvert).ToList();
        var targets = pendingPpt.Count > 0 ? pendingPpt : selectedPpt;
        if (targets.Count == 0)
        {
            StatusBlock.Text = "演示文稿版式没有改动，不需要重新转换。";
            PushLog("演示文稿版式：没有改动，未重新转换。");
            return;
        }

        var defaults = ReadDefaultTaskOptions();
        foreach (var row in targets)
        {
            row.PptDefaults = defaults;
            _convertedPreview.Remove(row);
        }

        StatusBlock.Text = $"正在按演示文稿版式重新转换 {targets.Count} 个文件…";
        PushLog($"演示文稿版式：开始应用并重新转换 {targets.Count} 个文件。");
        await ReconvertRowsAsync(targets).ConfigureAwait(true);
        var stillPending = targets.Where(r => r.IsPresentation && r.PptPendingReconvert).ToList();
        if (stillPending.Count > 0)
        {
            StatusBlock.Text = $"演示文稿版式应用失败：{stillPending.Count} 个文件未能完成转换，仍待应用（详见日志）。";
            PushLog("演示文稿版式：重新转换失败/未完成：" + string.Join("、", stillPending.Select(r => r.Label)));
        }
        else
        {
            StatusBlock.Text = $"演示文稿版式已应用并重新转换：{targets.Count} 个文件。";
            PushLog($"演示文稿版式：已应用并重新转换 {targets.Count} 个文件。");
        }

        UpdateRowSelectionUi();
    }

    internal const string PptPendingGateMessage = "有演示文稿版式已修改但尚未应用并重新转换，请先点『应用并重新转换』";

    /// <summary>打印闸门/应用重转前刷新全局默认快照，确保全局默认改动后行的 pending 及时反映。</summary>
    private void RefreshPptDefaultsSnapshot(IEnumerable<FileRow> rows)
    {
        DefaultTaskOptions? defaults = null;
        foreach (var row in rows)
        {
            if (!row.IsPresentation) continue;
            defaults ??= ReadDefaultTaskOptions();
            row.PptDefaults = defaults;
        }
    }

    /// <summary>待应用闸门：存在未应用重转的演示文稿行时返回 true（状态栏+日志中文提示，不启动打印）。</summary>
    internal bool BlockedByPendingPptReconvert(IEnumerable<FileRow>? rows = null, string? action = null)
    {
        var candidates = (rows ?? Files).ToList();
        RefreshPptDefaultsSnapshot(candidates);
        var pending = candidates.Where(r => r.IsPresentation && r.PptPendingReconvert).ToList();
        if (pending.Count == 0) return false;
        if (StatusBlock is not null) StatusBlock.Text = PptPendingGateMessage;
        var prefix = string.IsNullOrEmpty(action) ? "打印被拦截" : action + "被拦截";
        PushLog($"{prefix}：{PptPendingGateMessage}（{string.Join("、", pending.Select(r => r.Label))}）");
        return true;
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

    private void OnRowColorModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi) return;
        var tag = ComboTag(RowColorModeCombo);
        if (tag.Length == 0) return;
        var mode = ColorModes.Normalize(tag);
        ApplyToSelectedRows(row => row.ColorMode = mode);
        UpdateColorHintForSelection();
        StatusBlock.Text = mode switch
        {
            ColorModes.Color => "颜色模式：彩色（按彩打单价计费）",
            ColorModes.Bw => "颜色模式：纯黑白（按黑白单价计费）",
            _ => "颜色模式：灰度（按黑白单价计费）",
        };
    }

    private void OnRowPagesPerSheetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi || _activeTab is null || _activeTab.IsFrozen || !_nupRowUsable) return;
        if (!int.TryParse(ComboTag(RowPagesPerSheetCombo), NumberStyles.Integer, CultureInfo.InvariantCulture, out var nup)) return;
        nup = NupLayout.NormalizePagesPerSheet(nup);
        ApplyToSelectedRows(row =>
        {
            row.PagesPerSheet = row.NupApplies ? nup : 1;
            if (nup > 1) row.SimplexPages = "";
        });
        // 重新同步面板：N-up>1 时取消勾选封面单面并灰显（恢复 1 时不自动勾回）。
        UpdateRowSelectionUi();
        StatusBlock.Text = nup > 1
            ? $"每版打印 {nup} 页：已开启（物理页数按每版 {nup} 页折算；封面单面已停用）。"
            : "每版打印 1 页（正常打印，封面单面可用）。";
    }

    private void OnRowCollateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi || !_collateRowUsable) return;
        var collate = string.Equals(ComboTag(RowCollateCombo), "true", StringComparison.Ordinal);
        ApplyToSelectedRows(row => row.Collate = collate);
        StatusBlock.Text = collate ? "多份对照：对照（逐份成套 1,2,3 1,2,3）" : "多份对照：非对照（逐页连续 1,1,1 2,2,2）";
    }

    private async void OnRowEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi || _activeTab is null || _activeTab.IsFrozen) return;
        var tag = ComboTag(RowEngineCombo);
        var selected = SelectedRows();
        if (selected.Count == 0) return;

        if (_engineComboKind == "ppt" && selected.Any(r => r.IsPresentation))
        {
            if (tag is not (PptOptions.EnginePowerPoint or PptOptions.EngineWps or PptOptions.EngineLibreOffice)) return;
            var changed = new List<FileRow>();
            foreach (var row in selected.Where(r => r.IsPresentation))
            {
                if (!IsPptEngineAllowedForPath(tag, row.Path)) continue;
                var oldEngine = row.PptEngine;
                row.AgentEngine = tag;
                row.PptEngine = tag;
                if (!string.Equals(oldEngine, tag, StringComparison.OrdinalIgnoreCase))
                {
                    row.MarkPptEngineChanged();
                    _convertedPreview.Remove(row);
                    changed.Add(row);
                }
            }

            if (changed.Count > 0)
            {
                StatusBlock.Text = $"演示文稿转换引擎已改为 {PptEngineDisplayName(tag)}；旧转换已作废，请点『应用并重新转换』。";
                PushLog($"演示文稿引擎：{changed.Count} 个文件切换为 {tag}（待应用并重新转换）。");
            }

            UpdatePptHintForSelection(selected);
            RefreshTotals();
            return;
        }

        foreach (var row in selected)
        {
            if (row.IsPresentation) continue;
            row.AgentEngine = tag;
            if (tag is "" or "browser" or "wkhtmltopdf" or "pandoc") row.AgentMdEngine = tag;
            if (!row.IsPdf) _convertedPreview.Remove(row);
        }

        var toReconvert = selected.Where(r => !r.IsPdf && !r.IsPresentation).ToList();
        if (toReconvert.Count > 0)
        {
            await ReconvertRowsAsync(toReconvert).ConfigureAwait(true);
        }
        else
        {
            RefreshTotals();
        }
    }

    private static string PptEngineDisplayName(string engine) => engine switch
    {
        PptOptions.EngineWps => "WPS 演示",
        PptOptions.EngineLibreOffice => "LibreOffice",
        _ => "PowerPoint",
    };

    private async void OnRowImageOrientationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRowUi || _activeTab is null || _activeTab.IsFrozen) return;
        var tag = ComboTag(RowImageOrientationCombo);
        if (tag.Length == 0) return;
        var selected = SelectedRows();
        if (selected.Count == 0) return;
        foreach (var row in selected)
        {
            row.AgentImageOrientation = tag;
            if (IsImageRow(row)) _convertedPreview.Remove(row);
        }

        var images = selected.Where(IsImageRow).ToList();
        if (images.Count > 0)
        {
            await ReconvertRowsAsync(images).ConfigureAwait(true);
        }
        else
        {
            RefreshTotals();
        }
    }

    private async void OnRowBlankTailChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingRowUi || _activeTab is null || _activeTab.IsFrozen) return;
        var selected = SelectedRows();
        if (selected.Count == 0) return;
        var exclude = BlankTailExcludeCheck.IsChecked == true;
        await ApplyBlankTailExcludeAsync(selected, exclude).ConfigureAwait(true);
    }

    /// <summary>真实执行「排除末尾空白页」：对 PDF 或已转换预览 PDF 扫描末尾空白页并自动改写 PageRange，取消时还原。</summary>
    internal async Task ApplyBlankTailExcludeAsync(IReadOnlyList<FileRow> rows, bool exclude)
    {
        var excludedFiles = 0;
        var excludedPagesTotal = 0;
        foreach (var row in rows)
        {
            row.BlankTailExclude = exclude;
            if (!exclude)
            {
                if (_blankTailSavedRanges.TryGetValue(row, out var savedRange))
                {
                    row.PageRange = savedRange;
                    _blankTailSavedRanges.Remove(row);
                }

                continue;
            }

            var pdfPath = row.IsPdf
                ? row.StagedPath
                : (_convertedPreview.TryGetValue(row, out var converted) && File.Exists(converted) ? converted : null);
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath)) continue;

            var trailing = await Task.Run(() => PdfRasterizer.DetectTrailingBlankPages(pdfPath)).ConfigureAwait(true);
            var totalPages = row.PageCount ?? 0;
            if (totalPages <= 0)
            {
                try { totalPages = PdfRasterizer.GetPageCount(pdfPath); } catch (Exception) { totalPages = 0; }
            }

            if (trailing > 0 && totalPages > trailing)
            {
                if (!_blankTailSavedRanges.ContainsKey(row)) _blankTailSavedRanges[row] = row.PageRange ?? "";
                var keepEnd = totalPages - trailing;
                row.PageRange = keepEnd == 1 ? "1" : $"1-{keepEnd}";
                excludedFiles++;
                excludedPagesTotal += trailing;
                PushLog($"排除末尾空白页：{row.Label} 检测到末尾 {trailing} 页空白，页码范围已设为 {row.PageRange}。");
            }
        }

        RefreshTotals();
        StatusBlock.Text = exclude
            ? (excludedFiles > 0 ? $"已排除末尾空白页：{excludedFiles} 个文件共排除 {excludedPagesTotal} 页。" : "已开启排除末尾空白页（未检测到末尾空白页）。")
            : $"已恢复 {rows.Count} 个文件的末尾空白页。";
    }

    /// <summary>清缓存并重新转换/读取页数（右键「重新转换」、改引擎、改图片方向、应用表格版式共用）。</summary>
    internal async Task<int> ReconvertRowsAsync(IReadOnlyList<FileRow> rows)
    {
        if (rows.Count == 0) return 0;
        StatusBlock.Text = $"正在重新转换/检测 {rows.Count} 个文件…";
        var convertedCount = 0;
        foreach (var row in rows)
        {
            if (row.IsPdf)
            {
                await InspectAgentPdfRowsAsync(new[] { row }).ConfigureAwait(true);
                await CheckMissingPdfFontsAsync(new[] { row }).ConfigureAwait(true);
                continue;
            }

            _convertedPreview.Remove(row);
            var converted = await ConvertToPdfAsync(row, null, convertedCount + 1, CancellationToken.None).ConfigureAwait(true);
            if (converted is null) continue;
            convertedCount++;
            _convertedPreview[row] = converted;
            if (row.IsPresentation) MarkPptAppliedAfterConversion(row);
            try
            {
                var inspect = await _agentPdfInspect.InspectAsync(new[] { converted }).ConfigureAwait(true);
                var item = inspect.Items.FirstOrDefault();
                if (item?.Error is { } error) row.ApplyInspectError(error.Code, error.Message);
                else if (item?.Pages is int pages) row.ApplyInspect(pages, item.LandscapePages);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                row.ApplyInspectFailureText("转换后页数读取失败：" + exception.Message);
            }
        }

        RefreshTotals();
        StatusBlock.Text = $"重新转换/检测完成：{rows.Count} 个文件。";
        PushLog($"重新转换/检测：{rows.Count} 个文件。");
        return convertedCount;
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
        if (selected.Any(r => r.EffectivePagesPerSheet > 1))
        {
            // N-up>1 时封面单独打印不可用：强制取消勾选并清空单面页。
            _syncingRowUi = true;
            try
            {
                SimplexEnabledCheck.IsChecked = false;
            }
            finally
            {
                _syncingRowUi = false;
            }

            SimplexPagesRow.IsEnabled = false;
            SimplexPagesRow.Visibility = Visibility.Visible;
            return;
        }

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
        SimplexPagesRow.IsEnabled = !_activeTab.IsFrozen;
        RefreshTotals();
        StatusBlock.Text = on
            ? "封面单独打印：已开启（默认预填第 1 页，可改多段如 1,16-23）。"
            : "封面单独打印：已关闭（整份按单/双面设置打印）。";
    }

    private async void OnApplySheetLayoutClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab is null || _activeTab.IsFrozen) return;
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
        if (targets.Count == 0)
        {
            StatusBlock.Text = "当前选中行里没有表格文件。";
            PushLog("表格版式：未选中表格文件。");
            return;
        }

        foreach (var row in targets)
        {
            row.AgentXlsxOptionsJson = options.ToJsonString();
            _convertedPreview.Remove(row);
        }

        PushLog($"表格版式：已应用到 {targets.Count} 个表格文件，正在重新转换…");
        await ReconvertRowsAsync(targets).ConfigureAwait(true);
    }

    /// <summary>该行是否整份不需要背面（与 blank_split FileEntry.NeedsBackSide 同口径；按选定页数而非总页数判断）。</summary>
    internal static bool RowNeedsBackSide(FileRow row)
    {
        if (row.PageCount is not int pages || pages <= 0) return true;
        if (row.EffectiveDuplex != "on") return false;
        if (row.PhysicalPageCount is not int physical || physical <= 1) return false;
        if (row.EffectivePagesPerSheet > 1) return true;
        IReadOnlyList<int> selected;
        try
        {
            selected = CorePageRange.SelectedPages(row.PageRange, pages);
        }
        catch (ArgumentException)
        {
            selected = Enumerable.Range(1, pages).ToList();
        }

        if (selected.Count <= 1) return false;
        var simplex = CorePageRange.SimplexPageSet(row.PageRange, pages, row.SimplexPages);
        return simplex.Count < selected.Count;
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

    /// <summary>换选打印机后重判显隐：攒批模式开关仅手动双面队列可见（能力来自本地档案，缺省按自动双面/不显示）。</summary>
    private void UpdatePrinterDependentUi()
    {
        var manual = IsManualDuplexPrinter();
        if (StackModeCheck is not null)
        {
            StackModeCheck.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            if (!manual && StackModeCheck.IsChecked == true)
            {
                StackModeCheck.IsChecked = false;
            }
        }

        UpdateDuplexHintForSelection();
        UpdateColorHintForSelection();
        SyncStackListButton();
    }

    /// <summary>
    /// 对齐 Python _sync_stack_button：底部「攒批列表」按钮仅在存在活动纸叠或打印/排队任务时出现，
    /// 空纸叠 + 空队列一律隐藏，避免与「攒批模式」复选框并排冗余占位。
    /// </summary>
    internal void SyncStackListButton()
    {
        if (StackListButton is null) return;

        DuplexStackSnapshot? snap = null;
        if (_stackCoordinator is { Phase: StackRunPhase.AwaitingFlip or StackRunPhase.Running or StackRunPhase.AwaitingPickup or StackRunPhase.Tainted })
        {
            snap = _stackCoordinator.CurrentSnapshot;
        }

        var activeCount = _printingTabs.Count;
        var waitingCount = 0;
        try
        {
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var queueSnap = PrintQueueStore.Read(configPath);
            if (queueSnap.Readable && queueSnap.HasQueue)
            {
                waitingCount = queueSnap.Count;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        if (snap is { EntryCount: > 0 })
        {
            var taken = Math.Max(0, snap.TotalSheets - snap.PresentSheets);
            var text = $"攒批 {snap.PresentSheets}张/{snap.EntryCount}单";
            if (taken > 0) text += $"（已取走 {taken}）";
            if (activeCount > 0 || waitingCount > 0) text += $" · 打印中 {activeCount} · 排队 {waitingCount}";
            StackListButton.Content = text;
            StackListButton.Visibility = Visibility.Visible;
        }
        else if (activeCount > 0 || waitingCount > 0)
        {
            StackListButton.Content = $"打印中 {activeCount} · 排队 {waitingCount}";
            StackListButton.Visibility = Visibility.Visible;
        }
        else
        {
            StackListButton.Content = "攒批列表";
            StackListButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnStackModeChanged(object sender, RoutedEventArgs e)
    {
        if (StackModeCheck is null || StatusBlock is null) return;
        var on = StackModeCheck.IsChecked == true;
        StatusBlock.Text = on
            ? "攒批模式：已开启（点「开始打印」将并入当前纸叠先统一打第 1 趟）。"
            : "攒批模式：已关闭（点「开始打印」按普通逐单打印）。";
        PushLog(on ? "攒批模式已开启。" : "攒批模式已关闭。");
        SyncStackListButton();
    }

    /// <summary>解析当前顶栏所选打印队列名（若选「系统默认打印机」则解析真实系统默认队列名）。</summary>
    internal string ResolveActivePrinterName()
    {
        if (PrinterBox is not null && PrinterBox.SelectedIndex > 0 && PrinterBox.SelectedItem is string selected && !string.IsNullOrWhiteSpace(selected))
        {
            return selected.Trim();
        }

        try
        {
            var settings = new System.Drawing.Printing.PrinterSettings();
            if (settings.IsValid && !string.IsNullOrWhiteSpace(settings.PrinterName))
            {
                return settings.PrinterName.Trim();
            }
        }
        catch (Exception)
        {
        }

        return "";
    }

    /// <summary>读取当前顶栏所选打印队列的本地能力档案（ProfilesPathFor 必须传 print_config.json 文件路径）。</summary>
    internal PrinterProfile? ReadActivePrinterProfile(string? printerNameOverride = null) =>
        ReadPrinterProfile(string.IsNullOrWhiteSpace(printerNameOverride) ? ResolveActivePrinterName() : printerNameOverride.Trim());

    /// <summary>按队列名读取档案：独立 printer_profiles.json 优先，旧配置 print_config.printer_profiles 镜像兜底。</summary>
    internal PrinterProfile? ReadPrinterProfile(string? printerName)
    {
        var name = (printerName ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        try
        {
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var profilesPath = PrinterProfileStore.ProfilesPathFor(configPath);
            var read = PrinterProfileStore.ReadFile(profilesPath);
            if (read.Healthy && read.Profiles.TryGetValue(name, out var profile))
            {
                return profile;
            }

            var document = PrintConfigStore.Read(configPath);
            if (document.Root["printer_profiles"] is JsonObject mirror && mirror[name] is JsonNode node)
            {
                var element = JsonSerializer.SerializeToElement(node);
                if (element.ValueKind == JsonValueKind.Object)
                {
                    return PrinterProfileStore.ParseProfile(element);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException or NotSupportedException)
        {
        }

        return null;
    }

    /// <summary>新任务实际生效的默认颜色：队列覆写 &gt; 全局 default_task_options.color_mode &gt; grayscale。</summary>
    internal string EffectiveDefaultColorModeForActivePrinter(string? printerNameOverride = null)
    {
        var name = string.IsNullOrWhiteSpace(printerNameOverride) ? ResolveActivePrinterName() : printerNameOverride.Trim();
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            var options = DefaultTaskOptions.Read(document);
            return PrinterColorPolicy.EffectiveDefaultColorMode(options, ReadPrinterProfile(name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
        {
            return ColorModes.Default;
        }
    }

    /// <summary>
    /// 新加入文件继承默认任务参数（颜色按队列生效默认；N-up 仅适用格式生效；对照默认）；
    /// 已在列表中的行保留自己的行值，切换打印机或改默认都不覆盖它们。
    /// </summary>
    internal void ApplyNewRowDefaults(FileRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var color = ColorModes.Default;
        var pagesPerSheet = 1;
        var collate = true;
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            var options = DefaultTaskOptions.Read(document);
            color = PrinterColorPolicy.EffectiveDefaultColorMode(options, ReadActivePrinterProfile());
            pagesPerSheet = NupLayout.NormalizePagesPerSheet(options.PagesPerSheet);
            collate = options.Collate;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
        {
        }

        row.ColorMode = color;
        row.PagesPerSheet = row.NupApplies ? pagesPerSheet : 1;
        row.Collate = collate;
    }

    /// <summary>当前顶栏所选打印队列是否为手动翻纸机型（读取 PrinterProfileStore 权威结构：auto_duplex == false）。</summary>
    internal bool IsManualDuplexPrinter() => ReadActivePrinterProfile()?.AutoDuplex == false;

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
            && selected.All(row => row.PhysicalPageCount != 1 && !IsImageRow(row));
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
        var targetTab = _activeTab;
        if (targetTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已完成并冻结（只读）；请点「+」新建标签页。";
            return;
        }

        if (_printingTabs.Contains(targetTab))
        {
            StatusBlock.Text = "当前标签页正在打印中，请勿重复提交。";
            return;
        }

        if (Files.Count == 0)
        {
            PushLog("打印：文件列表为空。");
            StatusBlock.Text = "文件列表为空：请先添加文件。";
            return;
        }

        // M3 待应用闸门：演示文稿版式/引擎改了但尚未「应用并重新转换」→ 不启动打印（避免用旧 PDF）。
        if (BlockedByPendingPptReconvert(Files, "开始打印"))
        {
            return;
        }

        if (!IsTabFromCloud(targetTab))
        {
            var memberError = ValidateMemberGate(targetTab, "开始打印");
            if (memberError.Length > 0)
            {
                StatusBlock.Text = memberError;
                PushLog("开始打印被拦截：" + memberError);
                AppMessageBox.Show(this, memberError, "开始打印", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        // 硬规矩 13：含待补救半成品的文件禁止经普通入口重打，必须回「选项 → 半成品补救…」处理。
        var remedyRows = Files.Where(row => row.HasRemedyPending).ToList();
        if (remedyRows.Count > 0)
        {
            var names = string.Join("、", remedyRows.Select(r => $"{r.Label}({r.RemedyPending})"));
            StatusBlock.Text = "存在待补救半成品文件，请先在「选项 → 半成品补救…」处理。";
            PushLog($"打印被阻止（硬规矩 13）：以下文件有未结半成品补救记录：{names}");
            AppMessageBox.Show(
                this,
                $"当前列表包含尚未处理的半成品补救文件：\n{names}\n\n请前往「选项 → 半成品补救…」补打第 2 趟、整单重打或作废后再继续。",
                "存在待补救半成品",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var printerName = SelectedPrinterName();
        if (string.IsNullOrWhiteSpace(printerName))
        {
            AppMessageBox.Show(this, "未找到可用的打印机队列。请在顶栏选择打印队列，或在系统设置中添加打印机。", "开始打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusBlock.Text = "未选择打印机";
            return;
        }

        var manualPrinter = IsManualDuplexPrinter();
        var gate = new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printerName);

        // 攒批模式（仅手动双面机型）：把本单并入活动纸叠或新开一叠，先打第 1 趟并打开攒批窗。
        if (manualPrinter && StackModeCheck?.IsChecked == true)
        {
            targetTab.PrintStartedAt = DateTime.Now;
            _printingTabs.Add(targetTab);
            try
            {
                DuplexStackSnapshot stackSnap;
                if (_stackCoordinator is { Phase: StackRunPhase.AwaitingFlip })
                {
                    stackSnap = await AppendStackBatchAsync(gate).ConfigureAwait(true);
                }
                else
                {
                    stackSnap = await RunStackBatchAsync(gate).ConfigureAwait(true);
                }

                if (stackSnap.Phase == StackRunPhase.AwaitingFlip)
                {
                    targetTab.IsFrozen = true;
                    StatusBlock.Text = $"已入叠第 1 趟（当前纸叠 {stackSnap.EntryCount} 单 / {stackSnap.PresentSheets} 张），等待统一翻纸第 2 趟。";
                    PushLog($"攒批入叠成功：{stackSnap.EntryCount} 单 / {stackSnap.PresentSheets} 张（容量 {stackSnap.Capacity}）。");
                    ShowOrFocusStackWindow();
                }
                else
                {
                    StatusBlock.Text = "攒批入叠未成功：" + (stackSnap.Error ?? stackSnap.Phase.ToString());
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                StatusBlock.Text = "攒批入叠异常：" + exception.Message;
                PushLog("攒批入叠异常：" + exception.Message);
            }
            finally
            {
                _printingTabs.Remove(targetTab);
                if (ReferenceEquals(_activeTab, targetTab)) PrintButton.IsEnabled = !targetTab.IsFrozen;
                SyncStackListButton();
            }

            return;
        }

        // 硬规矩 15（忙不丢活）：另一批次正在打印时，不禁用按钮也不丢活，把本单构建后落盘排入本机打印队列，
        // 待当前批次结束后在同会话自动接上（重启后则由操作员在攒批/打印列表窗显式点「继续队列」）。
        if (_printOperationGate.CurrentCount == 0)
        {
            _printingTabs.Add(targetTab);
            try
            {
                var queuedJobs = await BuildPrintJobsAsync(gate, modeOverride: null, CancellationToken.None).ConfigureAwait(true);
                if (queuedJobs.Count == 0)
                {
                    StatusBlock.Text = "排队失败：当前标签页没有可打印的 PDF。";
                    return;
                }

                var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
                var batchId = PrintSprintCoordinator.EnqueueBatchToStore(configPath, queuedJobs, targetTab.Title);
                _sessionAutoQueueIds.Enqueue(batchId);
                targetTab.PrintStartedAt = DateTime.Now;
                targetTab.IsFrozen = true;
                StatusBlock.Text = $"打印忙：已排入本机打印队列（批次 #{batchId}，{queuedJobs.Count} 个任务），当前打印结束后自动接上。";
                PushLog($"打印忙已排队：标签页「{targetTab.Title}」入列批次 #{batchId}（{queuedJobs.Count} 个任务）。");
                if (_stackWindow is not null)
                {
                    await _stackWindow.RefreshStackAsync().ConfigureAwait(true);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                StatusBlock.Text = "排入打印队列失败：" + exception.Message;
                PushLog("排入打印队列失败：" + exception.Message);
            }
            finally
            {
                _printingTabs.Remove(targetTab);
                if (ReferenceEquals(_activeTab, targetTab)) PrintButton.IsEnabled = !targetTab.IsFrozen;
                SyncStackListButton();
            }

            return;
        }

        if (!IsTabFromCloud(targetTab))
        {
            await EnsureTabOrderNumberAsync(targetTab).ConfigureAwait(true);
        }

        targetTab.PrintStartedAt = DateTime.Now;
        if (!await ConfirmPrevOrderGateAsync().ConfigureAwait(true))
        {
            return;
        }

        var batchStartedUtc = DateTime.UtcNow;
        var activeProfile = ReadActivePrinterProfile(printerName);
        var estimatedSheets = ComputeTabTotal(targetTab).Sheets;

        _printingTabs.Add(targetTab);
        PrintProgressBar.Value = 5;
        StatusBlock.Text = $"正在开始打印（{printerName}，共 {Files.Count} 个文件，{(manualPrinter ? "手动双面机" : "自动双面/普通机")}）…";
        PushLog($"开始打印：打印机「{printerName}」，{Files.Count} 个文件（按逐文件单/双面路由）。");
        try
        {
            var snapshot = await RunPrintSprintAsync(gate, modeOverride: null).ConfigureAwait(true);
            if (snapshot.Phase == PrintJobPhase.Completed)
            {
                PrintProgressBar.Value = 100;
                targetTab.IsFrozen = true;
                StatusBlock.Text = "打印完成：标签页已冻结（只读）。";
                PushLog("打印完成，标签页已冻结。");
                if (!IsTabFromCloud(targetTab))
                {
                    await ReportCompletedLocalOrderAsync(targetTab).ConfigureAwait(true);
                }
                if (gate.IsPhysical)
                {
                    double estimate = 0;
                    if (snapshot.IsManualDuplex)
                    {
                        estimate = _printCoordinator?.LastManualTiming?.EstimateSeconds ?? 0;
                    }
                    else if (activeProfile is { NextOrderGate: true } && estimatedSheets > 0)
                    {
                        var timing = ManualDuplexTimingPolicy.Resolve(activeProfile, estimatedSheets);
                        estimate = timing.EstimateSeconds > 0 ? timing.EstimateSeconds : Math.Max(5.0, estimatedSheets * 3.0);
                    }

                    if (estimate > 0)
                    {
                        _prevOrderWatchDeadline = DateTime.UtcNow.AddSeconds(estimate + 30);
                        _prevOrderEstimateSeconds = estimate;
                        _prevOrderLabel = snapshot.Label ?? targetTab.Title;
                        _prevOrderPrinterName = printerName;
                        _prevOrderSheets = Math.Max(1, estimatedSheets);
                        _prevOrderStartedAtUtc = batchStartedUtc;
                        PushLog($"出纸观察：上一单预估 {estimate:0.#} 秒（+30 秒宽限），期内开始下一单会先确认出纸是否完成。");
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
            AppMessageBox.Show(this, "打印异常：" + exception.Message, "开始打印", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _printingTabs.Remove(targetTab);
            if (ReferenceEquals(_activeTab, targetTab)) PrintButton.IsEnabled = !targetTab.IsFrozen;
        }
    }

    /// <summary>
    /// D-4 上一单仍在出纸确认：在上一单出纸观察窗（预估+30秒宽限）内开始下一单时，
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
                if (!string.IsNullOrWhiteSpace(_prevOrderPrinterName) && _prevOrderSheets > 0 && _prevOrderStartedAtUtc != default)
                {
                    var elapsed = (DateTime.UtcNow - _prevOrderStartedAtUtc).TotalSeconds;
                    var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
                    if (PrintSprintCoordinator.RecordSpeedSample(configPath, _prevOrderPrinterName, _prevOrderSheets, elapsed))
                    {
                        PushLog($"出纸观察：操作员确认上一单已出完，已记录速度样本（{_prevOrderSheets} 张 / {elapsed:0.0} 秒）并放行下一单。");
                    }
                    else
                    {
                        PushLog("出纸观察：操作员确认上一单已出完，放行下一单。");
                    }
                }
                else
                {
                    PushLog("出纸观察：操作员确认上一单已出完，放行下一单。");
                }

                return true;
            case "expired":
                _prevOrderWatchDeadline = default;
                PushLog("出纸观察：等待到宽限结束自动放行下一单（未人工确认，不记录样本）。");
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
            await ToggleCloudConnectionAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            StatusBlock.Text = "连接云端失败：" + exception.Message;
            PushLog("云端连接失败：" + exception.Message);
        }
    }

    private void OnCloudStatusBadgeClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var options = ReadCloudOptions();
        if (!options.IsConfigured)
        {
            OpenSettingsDialog(initialPage: 1);
            return;
        }
        if (_ownedCloudRuntime is { Session.State: RealtimeChannelState.Connected })
        {
            OnPauseScheduleClick(sender, new RoutedEventArgs());
        }
        else
        {
            OpenSettingsDialog(initialPage: 1);
        }
    }

    internal string FormatCloudStatusBadgeText()
    {
        var options = ReadCloudOptions();
        if (!options.Enabled) return "本地模式";
        var runtime = _ownedCloudRuntime;
        if (runtime is null || !runtime.IsRunning) return "未连接";
        return runtime.Session.State switch
        {
            RealtimeChannelState.Connecting => "连接中…",
            RealtimeChannelState.Reconnecting => "重连中…",
            RealtimeChannelState.Faulted => "连接异常",
            RealtimeChannelState.Connected => FormatConnectedModeText(options),
            _ => "未连接",
        };
    }

    private string FormatConnectedModeText(CloudClientOptions options)
    {
        var pause = OrderSchedule.Evaluate(ReadCloudOrderSchedule(), DateTime.Now);
        if (options.TakeOrders)
        {
            if (pause.Paused)
            {
                var resume = pause.UntilText.Length > 0 ? pause.UntilText : "手动恢复";
                return $"仅转换（暂停接单 · {resume} 恢复）";
            }
            return "已连接（接单中）";
        }

        if (options.ConvertWorker)
        {
            return pause.Paused ? "仅转换（未接单 · 已暂停）" : "已连接（仅转换）";
        }
        return "已连接（未接单）";
    }

    internal void UpdateCloudBadge()
    {
        var options = ReadCloudOptions();
        var cloudVisible = options.Enabled ? Visibility.Visible : Visibility.Collapsed;
        CloudStatusText.Visibility = cloudVisible;
        ConnectCloudButton.Visibility = cloudVisible;

        var badgeText = FormatCloudStatusBadgeText();
        CloudStatusText.Text = badgeText;
        var running = _ownedCloudRuntime is { IsRunning: true };
        ConnectCloudButton.Content = running ? "断开云端" : "连接云端";

        if (options.Enabled && _ownedCloudRuntime is { Session.State: RealtimeChannelState.Connected })
        {
            var paused = IsOrderTakingPaused();
            CloudStatusText.SetResourceReference(
                TextBlock.ForegroundProperty,
                paused ? "WarningBrush" : (options.TakeOrders ? "SuccessBrush" : "SubtleForegroundBrush"));
        }
        else
        {
            CloudStatusText.SetResourceReference(TextBlock.ForegroundProperty, "CloudStatusOffBrush");
        }

        if (SettlementMenuItem is not null)
        {
            SettlementMenuItem.Header = options.Enabled ? "收支清算(_S)" : "收支统计(_S)";
            SettlementMenuItem.IsEnabled = !options.Enabled || _ownedCloudRuntime is { Session.State: RealtimeChannelState.Connected };
        }

        _tray?.UpdateTooltip(options.Enabled
            ? $"HN 打印工具 v{Hn.Update.BuildVersion.Current} · {badgeText}"
            : $"HN 打印工具 v{Hn.Update.BuildVersion.Current}");

        try
        {
            var outboxPending = new CloudStatusOutbox(CloudStatusOutbox.PathForDataDirectory(SprintDataDirectory)).ReadAll().Count;
            var localPending = OfflineOrderStore.ForDataDirectory(SprintDataDirectory).PendingCount();
            var pending = outboxPending + localPending;
            OfflineOrdersButton.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            OfflineOrdersButton.Content = $"离线未同步 {pending}";
            if (OfflineOrdersMenuItem is not null)
            {
                OfflineOrdersMenuItem.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
                OfflineOrdersMenuItem.Header = pending > 0 ? $"离线未同步订单…（{pending}）(_O)": "离线未同步订单…(_O)";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            OfflineOrdersButton.Visibility = Visibility.Collapsed;
            if (OfflineOrdersMenuItem is not null) OfflineOrdersMenuItem.Visibility = Visibility.Collapsed;
        }
        UpdateRemedyMenuBadge();
    }
}
