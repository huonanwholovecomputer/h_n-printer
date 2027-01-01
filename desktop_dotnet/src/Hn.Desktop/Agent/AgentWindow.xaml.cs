using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Agent.Client;
using Hn.Desktop.Engine;
using Microsoft.Win32;

namespace Hn.Desktop.Agent;

/// <summary>
/// 操作端：连本机 Python 主程序的 agent API，显示状态、标签页与文件，并做**必须人工确认**的
/// 写动作（改份数/页码范围、删除文件、上移/下移/置顶）与打印。
///
/// 边界：
///   · 文件写动作**只改主程序里的文件列表**，不碰打印管线；打印必须过两道闸门
///     （<c>AgentClient.PrintEnabled</c> 本地闸门 + 窗口二次确认），客户端每次只发一次
///     <c>tabs.print</c>，不重试、不循环；
///   · 确认框只在 UI 事件处理器里弹，本类暴露的方法（<see cref="ApplyFileEditAsync"/>、
///     <see cref="StartPrintAsync"/> 等）一律不弹框，<c>confirmed=false</c> 时连一个 HTTP 请求都不发；
///   · 写完（成功或失败）都重新 <c>tabs.get</c> 读回主程序里的真实值，表格绝不留在「以为改了」的状态；
///   · 窗口 <c>Loaded</c> 后每 2 秒轮询一次 <c>status</c>（<see cref="PollOnceAsync"/>），
///     只刷连接条与按钮状态，不重建标签页/文件表、不打断操作员选中；关窗停表。
/// </summary>
public partial class AgentWindow : Window
{
    /// <summary>
    /// 「置顶」哨兵：真程序的 <c>files.reorder</c> 只认 <c>delta=-1/+1</c> 或 <c>position=top</c>，
    /// 置顶没法用普通 delta 表达。传这个值 ⇒ 改发 <c>position="top"</c>；其它值必须是 -1 / +1。
    /// </summary>
    public const int MoveToTopDelta = int.MinValue;

    private readonly AgentClient _client;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _suppressTabSelection;
    private bool _pollInFlight;
    private bool _closed;
    private bool _needsFullRefreshOnReconnect;
    private string? _lastWriteBlocked;
    private string? _lastPrintBlocked;

    public AgentWindow(AgentClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        InitializeComponent();
        TabList.ItemsSource = Tabs;
        JobList.ItemsSource = Jobs;
        UpdateWriteControls();
        _pollTimer.Tick += OnPollTick;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    public ObservableCollection<AgentTabRow> Tabs { get; } = new();

    public ObservableCollection<AgentJob> Jobs { get; } = new();

    public AgentStatus? Status { get; private set; }

    public AgentTabDetail? SelectedTab { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>最近一次写失败的人话（带错误码）；成功或未写过时为 null。</summary>
    public string? LastWriteError { get; private set; }

    /// <summary>最近一次打印失败的人话（带错误码）；成功或未打印过时为 null。</summary>
    public string? LastPrintError { get; private set; }

    public AgentJob? SelectedJob => JobList.SelectedItem as AgentJob;

    /// <summary>主程序空闲、且当前标签页既没冻结也没在打印时才允许写。</summary>
    public bool CanWrite => WriteBlockedReason() is null;

    /// <summary>
    /// 允许打印的条件：连接正常 + 打印闸门开启 + 有选中标签页 + 未 busy/冻结/打印中 +
    /// 标签页里有文件 + 页数都已统计出来。
    /// </summary>
    public bool CanPrint =>
        Status is { } status
        && _client.PrintEnabled
        && SelectedTab is { } tab
        && !status.Busy
        && !tab.Frozen
        && !tab.Printing
        && tab.Files > 0
        && !tab.PagesUnknown;

    /// <summary>写按钮的实际可用状态（自检用；busy/冻结时必须全部为 false）。</summary>
    public bool WriteButtonsEnabled =>
        ApplyEditButton.IsEnabled
        && AddFilesButton.IsEnabled
        && RemoveButton.IsEnabled
        && MoveUpButton.IsEnabled
        && MoveDownButton.IsEnabled
        && MoveTopButton.IsEnabled;

    /// <summary>「开始打印」按钮的实际可用状态（自检用）。</summary>
    public bool PrintButtonEnabled => PrintButton.IsEnabled;

    /// <summary>「攒批/队列（只读）…」按钮是否可用（Q4 只做无头断言，弹窗需人工点）。</summary>
    public bool StackEntryEnabled => StackEntryButton.IsEnabled;

    /// <summary>写面板的提示/禁用原因文案。</summary>
    public string WriteHintText => WriteHintBlock.Text;

    /// <summary>打印面板的提示/状态文案。</summary>
    public string PrintHintText => PrintHintBlock.Text;

    /// <summary>错误条当前是否可见（失败必须可见）。</summary>
    public bool WriteErrorVisible => WriteErrorBar.Visibility == Visibility.Visible;

    public bool Connected => Status is not null;

    public string HeaderText => HeaderBlock.Text;

    private string? SelectedTabKey =>
        (TabList.SelectedItem as AgentTabRow)?.Tab ?? SelectedTab?.Tab;

    /// <summary>读一次 status + tabs_list，再读当前标签页的文件；连不上只改文案，不弹异常。</summary>
    public async Task RefreshAsync()
    {
        var keepTab = SelectedTabKey;
        try
        {
            Status = await _client.StatusAsync().ConfigureAwait(true);
            var tabs = await _client.TabsListAsync().ConfigureAwait(true);
            LastError = null;
            _needsFullRefreshOnReconnect = false;
            ApplyStatusAndTabs(Status, tabs, keepTab);
        }
        catch (AgentException exception)
        {
            LastError = $"[{exception.Code}] {exception.Message}";
            Status = null;
            SelectedTab = null;
            Tabs.Clear();
            Jobs.Clear();
            JobsHeader.Text = "文件（未连接）";
            HeaderBlock.Text = "未连接：" + Friendly(exception);
            _needsFullRefreshOnReconnect = true;
            SyncTabEditFields();
            UpdateWriteControls();
            return;
        }

        var key = SelectedTabKey;
        if (key is null)
        {
            UpdateWriteControls();
            return;
        }

        await SelectTabAsync(key).ConfigureAwait(true);
    }

    /// <summary>读某个标签页的文件列表。</summary>
    public async Task SelectTabAsync(string tab)
    {
        try
        {
            var detail = await _client.TabsGetAsync(tab).ConfigureAwait(true);
            LastError = null;
            SelectedTab = detail;
            SyncTabSelection(tab);
            LoadJobs(detail.Jobs, preferredIndex: -1, preferredName: null, selectRow: true);
            UpdateJobsHeader();
            SyncTabEditFields();
        }
        catch (AgentException exception)
        {
            LastError = $"[{exception.Code}] {exception.Message}";
            SelectedTab = null;
            Jobs.Clear();
            JobList.SelectedIndex = -1;
            JobsHeader.Text = "文件（读取失败）";
            SyncTabEditFields();
        }

        UpdateWriteControls();
    }

    /// <summary>自检用：按序号选中标签页并读文件。</summary>
    public async Task SelectTabAtAsync(int index)
    {
        if (index < 0 || index >= Tabs.Count)
        {
            return;
        }

        _suppressTabSelection = true;
        TabList.SelectedIndex = index;
        _suppressTabSelection = false;
        await SelectTabAsync(Tabs[index].Tab).ConfigureAwait(true);
    }

    // ══════════════════════════════════════════════════════════════════
    // 写动作（不弹框；确认在 UI 事件处理器里做）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 改份数 + 页码范围：<c>files.update</c>（params: tab, index, copies, page_range）。
    /// <paramref name="confirmed"/> 为 false 时**不发任何请求**，直接返回 false。
    /// </summary>
    public Task<bool> ApplyFileEditAsync(int index, int copies, string pageRange, bool confirmed) =>
        ApplyFileChangesAsync(index, copies, pageRange, displayName: null, confirmed);

    /// <summary>
    /// 改文件显示名：<c>files.update</c>（params: tab, index, display_name）。
    /// <paramref name="confirmed"/> 为 false 时一个请求都不发。
    /// </summary>
    public Task<bool> RenameFileAsync(int index, string displayName, bool confirmed) =>
        ApplyFileChangesAsync(index, copies: null, pageRange: null, displayName, confirmed);

    /// <summary>
    /// files.update 的统一实现：份数 / 页码范围 / 显示名可以一次提交
    /// （界面「应用修改」只发一次请求；null = 本次不改该字段）。
    /// </summary>
    private async Task<bool> ApplyFileChangesAsync(
        int index,
        int? copies,
        string? pageRange,
        string? displayName,
        bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (!TryResolveWriteTarget(index, out var tab, out var job, out var targetError))
        {
            ShowWriteError(targetError!, reloaded: false);
            return false;
        }

        var range = pageRange;
        if (copies is { } copiesValue)
        {
            if (!TryValidateEdit(copiesValue, pageRange ?? string.Empty, out var normalizedRange, out var validationError))
            {
                ShowWriteError(validationError!, reloaded: false);
                return false;
            }

            range = normalizedRange;
        }

        var newName = displayName?.Trim();
        if (displayName is not null && string.IsNullOrEmpty(newName))
        {
            ShowWriteError("[invalid] 显示名不能为空（留空表示不改名）。", reloaded: false);
            return false;
        }

        if (!CanWrite)
        {
            ShowWriteError(BlockedWriteError(), reloaded: false);
            return false;
        }

        var fields = new Dictionary<string, object?>();
        if (copies is { } copiesParameter)
        {
            fields["copies"] = copiesParameter;
        }

        if (range is not null)
        {
            fields["page_range"] = range;
        }

        if (newName is not null)
        {
            fields["display_name"] = newName;
        }

        ClearWriteError();
        var oldName = job.Name;
        var changes = new List<string>();
        if (copies is { } copiesText)
        {
            changes.Add($"份数 {copiesText}");
        }

        if (range is not null)
        {
            changes.Add($"页码范围 {DisplayRange(range)}");
        }

        if (newName is not null)
        {
            changes.Add($"显示名 {newName}");
        }

        try
        {
            await _client.FilesUpdateAsync(tab, index, fields).ConfigureAwait(true);
            await RefreshAfterWriteAsync(tab, index, newName ?? oldName).ConfigureAwait(true);
            SetWriteHint(
                $"已应用：{newName ?? oldName} {string.Join("、", changes)}（已重新读取核对）。",
                success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAfterWriteAsync(tab, index, oldName).ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    /// <summary>删除第 index 个文件：<c>files.remove</c>（params: tab, index）。未确认不发请求。</summary>
    public async Task<bool> RemoveFileAsync(int index, bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (!TryResolveWriteTarget(index, out var tab, out var job, out var targetError))
        {
            ShowWriteError(targetError!, reloaded: false);
            return false;
        }

        if (!CanWrite)
        {
            ShowWriteError(BlockedWriteError(), reloaded: false);
            return false;
        }

        ClearWriteError();
        var name = job.Name;
        try
        {
            await _client.FilesRemoveAsync(tab, index).ConfigureAwait(true);
            await RefreshAfterWriteAsync(tab, index, name).ConfigureAwait(true);
            SetWriteHint($"已删除：{name}（标签页 {tab} 现在 {Jobs.Count} 个文件，已重新读取）。", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAfterWriteAsync(tab, index, name).ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    /// <summary>
    /// 挪动第 index 个文件：<c>files.reorder</c>（params: tab, index，外加 delta 或 position）。
    /// <paramref name="delta"/> = -1 上移 / +1 下移；<see cref="MoveToTopDelta"/> = 置顶（发 position="top"）。
    /// 未确认不发请求。
    /// </summary>
    public async Task<bool> MoveFileAsync(int index, int delta, bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (delta != -1 && delta != 1 && delta != MoveToTopDelta)
        {
            ShowWriteError(
                "[invalid] 挪动只支持上移（delta=-1）、下移（delta=1）或置顶（MoveToTopDelta）。",
                reloaded: false);
            return false;
        }

        if (!TryResolveWriteTarget(index, out var tab, out var job, out var targetError))
        {
            ShowWriteError(targetError!, reloaded: false);
            return false;
        }

        if (!CanWrite)
        {
            ShowWriteError(BlockedWriteError(), reloaded: false);
            return false;
        }

        ClearWriteError();
        var position = delta == MoveToTopDelta ? "top" : null;
        int? deltaParameter = position is null ? delta : null;
        var name = job.Name;
        var action = position is not null ? "置顶" : delta < 0 ? "上移一位" : "下移一位";

        try
        {
            await _client.FilesReorderAsync(tab, index, delta: deltaParameter, position: position)
                .ConfigureAwait(true);
            await RefreshAfterWriteAsync(tab, index, name).ConfigureAwait(true);
            SetWriteHint($"已{action}：{name}（已重新读取顺序）。", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAfterWriteAsync(tab, index, name).ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // 标签页 / 添加文件（不弹框；确认在 UI 事件处理器里做）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>新建标签页并切过去：<c>tabs.create</c>（switch=true）。未确认不发请求。</summary>
    public async Task<bool> CreateTabAsync(bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (Status is null)
        {
            ShowWriteError("[not_running] 还没有连接主程序，先点「刷新」。", reloaded: false);
            return false;
        }

        ClearWriteError();
        try
        {
            var tab = await _client.TabsCreateAsync(switchTo: true).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(tab))
            {
                ShowWriteError("[internal] 主程序没有返回新标签页号。", reloaded: false);
                return false;
            }

            await RefreshAfterWriteAsync(tab, preferredIndex: -1, preferredName: null).ConfigureAwait(true);
            SetTabHint($"已新建并切到标签页 {tab}（已重新读取）。", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAsync().ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    /// <summary>
    /// 改标签页备注/加急：<c>tabs.update</c>（params: tab, remark, urgency）。
    /// 加急的合法值来自主程序配置，本地不猜；服务端 <c>invalid</c> 时把人话原样显示。
    /// 未确认不发请求。
    /// </summary>
    public async Task<bool> UpdateTabAsync(string tab, string remark, string urgency, bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (SelectedTab is null || !string.Equals(SelectedTab.Tab, tab, StringComparison.Ordinal))
        {
            ShowWriteError(
                $"[invalid] 只能改当前选中的标签页（现在选中 {SelectedTab?.Tab ?? "无"}）。",
                reloaded: false);
            return false;
        }

        var urgencyText = (urgency ?? string.Empty).Trim();
        if (urgencyText.Length == 0)
        {
            ShowWriteError("[invalid] 加急不能为空：按主程序配置填写（例如 低/中/高）。", reloaded: false);
            return false;
        }

        if (!CanWrite)
        {
            ShowWriteError(BlockedWriteError(), reloaded: false);
            return false;
        }

        ClearWriteError();
        var fields = new Dictionary<string, object?>
        {
            ["remark"] = remark ?? string.Empty,
            ["urgency"] = urgencyText,
        };

        try
        {
            await _client.TabsUpdateAsync(tab, fields).ConfigureAwait(true);
            await RefreshAfterWriteAsync(tab, SelectedJob?.Index ?? -1, SelectedJob?.Name).ConfigureAwait(true);
            SetTabHint($"已应用标签页 {tab} 的备注/加急（已重新读取）。", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAfterWriteAsync(tab, SelectedJob?.Index ?? -1, SelectedJob?.Name).ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    /// <summary>
    /// 往当前标签页添加文件：<c>files.add</c>（params: tab, paths, new_tab=false, switch=true）。
    /// 只加列表、不打印；未确认不发请求。
    /// </summary>
    public async Task<bool> AddFilesAsync(string tab, IReadOnlyList<string> paths, bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (SelectedTab is null || !string.Equals(SelectedTab.Tab, tab, StringComparison.Ordinal))
        {
            ShowWriteError(
                $"[invalid] 只能往当前选中的标签页添加文件（现在选中 {SelectedTab?.Tab ?? "无"}）。",
                reloaded: false);
            return false;
        }

        if (paths is null || paths.Count == 0)
        {
            ShowWriteError("[invalid] 没有要添加的文件。", reloaded: false);
            return false;
        }

        if (!CanWrite)
        {
            ShowWriteError(BlockedWriteError(), reloaded: false);
            return false;
        }

        ClearWriteError();
        try
        {
            var result = await _client
                .FilesAddAsync(tab, paths, newTab: false, switchTo: true)
                .ConfigureAwait(true);
            if (result.Added <= 0)
            {
                await RefreshAfterWriteAsync(tab, preferredIndex: -1, preferredName: null).ConfigureAwait(true);
                ShowWriteError(
                    "[rejected] 没有文件被加入（可能已在列表里，或格式不支持/被拒）；详见主程序日志。",
                    reloaded: true);
                return false;
            }

            await RefreshAfterWriteAsync(tab, preferredIndex: -1, preferredName: null).ConfigureAwait(true);
            var firstName = result.Jobs.FirstOrDefault()?.Name;
            if (!string.IsNullOrEmpty(firstName))
            {
                SelectJobByName(firstName);
            }

            SetWriteHint($"已添加 {result.Added} 个文件到标签页 {tab}（已重新读取）。", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            var message = DescribeWriteError(exception);
            await RefreshAfterWriteAsync(tab, preferredIndex: -1, preferredName: null).ConfigureAwait(true);
            ShowWriteError(message, reloaded: true);
            return false;
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // 打印（不弹框；二次确认在 UI 事件处理器里做）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 开始打印：<c>tabs.print</c>（params: tab, confirm=true），**每次只发一次**，绝不重试
    /// （打印重试 = 重复出纸）。<paramref name="confirmed"/> 为 false 时一个请求都不发、直接返回 false；
    /// 本地打印闸门（<see cref="AgentClient.PrintEnabled"/>）关着时同样不发请求。
    /// </summary>
    public async Task<bool> StartPrintAsync(string tab, bool confirmed)
    {
        if (!confirmed)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(tab))
        {
            ShowPrintError("[invalid] 没有指定要打印的标签页。");
            return false;
        }

        if (SelectedTab is not { } selected || !string.Equals(selected.Tab, tab, StringComparison.Ordinal))
        {
            ShowPrintError($"[invalid] 只能打印当前选中的标签页（现在选中 {SelectedTab?.Tab ?? "无"}）。");
            return false;
        }

        if (!_client.PrintEnabled)
        {
            ShowPrintError(PrintDisabledMessage());
            return false;
        }

        if (!CanPrint)
        {
            ShowPrintError(BlockedPrintError());
            return false;
        }

        ClearErrorBar();
        LastPrintError = null;
        try
        {
            var result = await _client.PrintAsync(tab).ConfigureAwait(true);

            // 立刻刷一次 status（只读）：busy/printing_tab 与按钮状态马上反映出来。
            await RefreshStatusOnlyAsync().ConfigureAwait(true);
            SetPrintHint($"已开始打印：标签页 {tab}（{result.Files} 个文件）", success: true);
            return true;
        }
        catch (AgentException exception)
        {
            // 不重试：失败只报人话，打印请求只发过这一次。
            ShowPrintError(DescribePrintError(exception));
            return false;
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // 内部：刷新 / 映射
    // ══════════════════════════════════════════════════════════════════

    private void ApplyStatusAndTabs(AgentStatus status, AgentTabList list, string? selectTabKey)
    {
        Tabs.Clear();
        foreach (var tab in list.Tabs)
        {
            Tabs.Add(new AgentTabRow(tab));
        }

        HeaderBlock.Text = BuildHeaderText(status, list.Tabs.Count);

        if (Tabs.Count == 0)
        {
            SelectedTab = null;
            Jobs.Clear();
            JobsHeader.Text = "文件（主程序里还没有标签页）";
            _suppressTabSelection = true;
            TabList.SelectedIndex = -1;
            _suppressTabSelection = false;
            SyncTabEditFields();
            UpdateWriteControls();
            return;
        }

        var index = -1;
        if (!string.IsNullOrEmpty(selectTabKey))
        {
            index = FindTabIndex(selectTabKey);
        }

        if (index < 0 && !string.IsNullOrEmpty(status.CurrentTab))
        {
            index = FindTabIndex(status.CurrentTab);
        }

        if (index < 0)
        {
            index = 0;
        }

        _suppressTabSelection = true;
        TabList.SelectedIndex = index;
        _suppressTabSelection = false;
    }

    private string BuildHeaderText(AgentStatus status, int tabCount)
    {
        var port = _client.LastState?.Port;
        var state = status.Busy
            ? string.IsNullOrEmpty(status.PrintingTab)
                ? "忙碌"
                : $"忙碌（正在打印标签页 {status.PrintingTab}）"
            : "空闲";
        return $"已连接 v{status.Version}（pid {status.Pid}"
            + (port is > 0 ? $"，端口 {port}" : string.Empty)
            + $"）· {state}"
            + $" · 攒批 {(status.StackMode ? "开" : "关")}"
            + (string.IsNullOrWhiteSpace(status.PrinterName) ? string.Empty : $" · {status.PrinterName}")
            + (status.CloudEnabled
                ? $" · 云端 {(status.CloudConnected ? "已连" : "未连")}"
                : string.Empty)
            + $" · 共 {tabCount} 个标签页"
            + $" · 待处理请求 {status.PendingCalls}";
    }

    /// <summary>
    /// Q2 轮询：每 2 秒只发一次 <c>status</c>，只刷连接条与按钮；不重建标签页/文件表
    /// （避免打断操作员选中）。上一拍没回来时跳过这一拍；断线后恢复会自动做一次完整只读刷新。
    /// </summary>
    public async Task PollOnceAsync()
    {
        if (_closed || _pollInFlight)
        {
            return;
        }

        _pollInFlight = true;
        try
        {
            var connected = await RefreshStatusOnlyAsync().ConfigureAwait(true);
            if (!connected)
            {
                _needsFullRefreshOnReconnect = true;
            }
            else if (_needsFullRefreshOnReconnect)
            {
                // 断线恢复：先显示已连接，再做一次完整只读刷新把标签页/文件表拉回真实值。
                _needsFullRefreshOnReconnect = false;
                await RefreshAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    /// <summary>只发 status：连接条（busy/printing_tab/pending_calls/stack_mode）+ 按钮状态。</summary>
    private async Task<bool> RefreshStatusOnlyAsync()
    {
        try
        {
            Status = await _client.StatusAsync().ConfigureAwait(true);
            LastError = null;
            if (SelectedTab is not null)
            {
                // status.printing_tab 只在 busy 时有值：借它及时解除「正在打印」，
                // 否则打印结束后 CanWrite/CanPrint 要等下一次完整刷新才恢复。
                SelectedTab.Printing = string.Equals(
                    Status.PrintingTab,
                    SelectedTab.Tab,
                    StringComparison.Ordinal);
            }

            HeaderBlock.Text = BuildHeaderText(Status, Tabs.Count);
            ApplyPolledStatus();
            return true;
        }
        catch (AgentException exception)
        {
            Status = null;
            LastError = $"[{exception.Code}] {exception.Message}";
            HeaderBlock.Text = "未连接：" + Friendly(exception);
            ApplyPolledStatus();
            return false;
        }
    }

    private void ApplyPolledStatus()
    {
        UpdateControlStates();
        UpdateWriteHint(force: false);
        UpdatePrintHint(force: false);
    }

    /// <summary>
    /// 写完（成功或失败）重新读回：status + tabs.list 刷连接条/左栏，再 tabs.get 刷当前表格。
    /// 成功时按文件名保持选中同一份文件；删除时选到被删位置附近的下一行。
    /// </summary>
    private async Task RefreshAfterWriteAsync(string tab, int preferredIndex, string? preferredName)
    {
        try
        {
            Status = await _client.StatusAsync().ConfigureAwait(true);
            var tabs = await _client.TabsListAsync().ConfigureAwait(true);
            ApplyStatusAndTabs(Status, tabs, tab);
        }
        catch (AgentException exception)
        {
            LastError = $"[{exception.Code}] {exception.Message}";
        }

        var key = FindTabIndex(tab) >= 0 ? tab : SelectedTabKey;
        if (key is null)
        {
            SelectedTab = null;
            Jobs.Clear();
            JobsHeader.Text = "文件（主程序里还没有标签页）";
            SyncTabEditFields();
            UpdateWriteControls();
            return;
        }

        try
        {
            var detail = await _client.TabsGetAsync(key).ConfigureAwait(true);
            SelectedTab = detail;
            SyncTabSelection(key);
            LoadJobs(detail.Jobs, preferredIndex, preferredName, selectRow: true);
            UpdateJobsHeader();
            SyncTabEditFields();
        }
        catch (AgentException exception)
        {
            LastError = $"[{exception.Code}] {exception.Message}";
            Jobs.Clear();
            JobList.SelectedIndex = -1;
            JobsHeader.Text = "文件（读取失败）";
        }

        UpdateWriteControls();
    }

    private void LoadJobs(
        IReadOnlyList<AgentJob> jobs,
        int preferredIndex,
        string? preferredName,
        bool selectRow)
    {
        Jobs.Clear();
        foreach (var job in jobs)
        {
            Jobs.Add(job);
        }

        if (!selectRow || Jobs.Count == 0)
        {
            JobList.SelectedIndex = -1;
            return;
        }

        AgentJob? target = null;
        if (!string.IsNullOrEmpty(preferredName))
        {
            target = Jobs.FirstOrDefault(job => string.Equals(job.Name, preferredName, StringComparison.Ordinal));
        }

        if (target is null && preferredIndex >= 0 && preferredIndex < Jobs.Count)
        {
            target = Jobs[preferredIndex];
        }

        JobList.SelectedItem = target ?? Jobs[0];
    }

    private void SelectJobByName(string name)
    {
        var target = Jobs.FirstOrDefault(job => string.Equals(job.Name, name, StringComparison.Ordinal));
        if (target is not null)
        {
            JobList.SelectedItem = target;
        }
    }

    /// <summary>把当前标签页的备注/加急/摘要同步到编辑框（读回后也走这里）。</summary>
    private void SyncTabEditFields()
    {
        if (SelectedTab is { } tab)
        {
            RemarkBox.Text = tab.Remark;
            UrgencyBox.Text = tab.Urgency;
            SelectedTabBlock.Text = $"当前标签页：{tab.Tab}（{tab.Files} 个文件 / {tab.Pages} 页）";
        }
        else
        {
            RemarkBox.Text = string.Empty;
            UrgencyBox.Text = string.Empty;
            SelectedTabBlock.Text = "当前标签页：未选中";
        }
    }

    private void UpdateJobsHeader()
    {
        if (SelectedTab is null)
        {
            JobsHeader.Text = "文件（未选中标签页）";
            return;
        }

        JobsHeader.Text =
            $"文件（标签页 {SelectedTab.Tab}：{SelectedTab.Files} 个 / {SelectedTab.Pages} 页"
            + $" / ¥{SelectedTab.Cost:0.00}）";
    }

    private void SyncTabSelection(string tab)
    {
        var index = FindTabIndex(tab);
        if (index < 0 || TabList.SelectedIndex == index)
        {
            return;
        }

        _suppressTabSelection = true;
        TabList.SelectedIndex = index;
        _suppressTabSelection = false;
    }

    private int FindTabIndex(string tab)
    {
        for (var i = 0; i < Tabs.Count; i++)
        {
            if (string.Equals(Tabs[i].Tab, tab, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    // ══════════════════════════════════════════════════════════════════
    // 内部：校验 / 人话 / 控件状态
    // ══════════════════════════════════════════════════════════════════

    private bool TryResolveWriteTarget(int index, out string tab, out AgentJob job, out string? error)
    {
        tab = SelectedTab?.Tab ?? string.Empty;
        job = null!;

        if (SelectedTab is null || tab.Length == 0)
        {
            error = "[not_found] 还没有选中标签页（先点「刷新」再选一个标签页）。";
            return false;
        }

        if (index < 0 || index >= Jobs.Count)
        {
            error = $"[not_found] 标签页 {tab} 没有第 {index} 个文件（当前表里 {Jobs.Count} 个，序号从 0 开始）。";
            return false;
        }

        job = Jobs[index];
        error = null;
        return true;
    }

    /// <summary>本地先校验（份数 1~99、页码范围字符集）；不合法时不发请求。</summary>
    private static bool TryValidateEdit(
        int copies,
        string pageRange,
        out string normalizedRange,
        out string? error)
    {
        normalizedRange = (pageRange ?? string.Empty).Trim();
        error = null;

        if (copies is < 1 or > 99)
        {
            error = $"[invalid] 份数只能是 1~99 的整数（收到 {copies}）。";
            return false;
        }

        if (normalizedRange.Length == 0)
        {
            return true;
        }

        var hasDigit = false;
        foreach (var value in normalizedRange)
        {
            if (value is >= '0' and <= '9')
            {
                hasDigit = true;
                continue;
            }

            if (value is ',' or '-' or ' ')
            {
                continue;
            }

            error = "[invalid] 页码范围只能用数字、逗号和短横线，例如 1-3,5；留空表示全部页。";
            return false;
        }

        if (!hasDigit)
        {
            error = "[invalid] 页码范围里没有数字，例如 1-3,5；留空表示全部页。";
            return false;
        }

        return true;
    }

    private static string DisplayRange(string range) =>
        string.IsNullOrWhiteSpace(range) ? "全部页" : range;

    private static string DisplayText(string value) =>
        string.IsNullOrWhiteSpace(value) ? "（空）" : value;

    private string? WriteBlockedReason()
    {
        if (Status is null)
        {
            return "还没有连接主程序（点「刷新」读取状态）。";
        }

        if (Status.Busy)
        {
            return "主程序正忙（打印或攒批中），写按钮先禁用；等它空闲后点「刷新」。";
        }

        if (SelectedTab is null)
        {
            return "先选中一个标签页。";
        }

        if (SelectedTab.Frozen)
        {
            return $"标签页 {SelectedTab.Tab} 已冻结（打印过的订单快照），不能改。";
        }

        if (SelectedTab.Printing)
        {
            return $"标签页 {SelectedTab.Tab} 正在打印，不能改。";
        }

        return null;
    }

    private string BlockedWriteError()
    {
        if (Status is null)
        {
            return "[not_running] 还没有连接主程序，先点「刷新」。";
        }

        if (Status.Busy)
        {
            return "[busy] 主程序正忙（打印或攒批中），等它空闲再改。";
        }

        if (SelectedTab is null)
        {
            return "[not_found] 还没有选中标签页。";
        }

        if (SelectedTab.Frozen)
        {
            return $"[frozen] 标签页 {SelectedTab.Tab} 已冻结（打印过的订单快照），不能改。";
        }

        if (SelectedTab.Printing)
        {
            return $"[busy] 标签页 {SelectedTab.Tab} 正在打印，不能改。";
        }

        return "[busy] 现在不能写。";
    }

    private static string DescribeWriteError(AgentException exception)
    {
        if (exception.Code == "unauthorized" || exception.HttpStatus == 401)
        {
            return $"[{exception.Code}] 令牌不对（agent_api.json 与主程序不一致；重开主程序会刷新）。";
        }

        var human = exception.Code switch
        {
            "frozen" => "标签页已冻结（打印过的订单快照），不能修改。",
            "busy" => "标签页正在打印或主程序正忙，等这一批打完再改。",
            "cloud_order" or "cloud_locked" => "这一单来自云端，内容/顺序在手机端定稿，本地不能改。",
            "not_found" => "标签页或文件已经不存在了（列表已变，已重新读取）。",
            "invalid" => "主程序认为参数不合法：" + exception.Message,
            "confirm_required" => "主程序要求显式确认，操作端没有带确认位。",
            "empty" => "标签页里没有文件。",
            "rejected" => "没有文件被加入（可能已在列表里、格式不支持，或全部被拒）；详见主程序日志。",
            AgentErrorCodes.NotRunning => "主程序未运行或已退出（连不上回环控制接口）。",
            AgentErrorCodes.Timeout => "主程序在超时时间内没有响应（可能被对话框挡住或正在打印）。",
            _ => string.IsNullOrWhiteSpace(exception.Message) ? "主程序拒绝了这次修改。" : exception.Message,
        };

        return $"[{exception.Code}] {human}";
    }

    private static string PrintDisabledHint() =>
        "打印闸门未开启：设置环境变量 HN_AGENT_ALLOW_PRINT=1 后重启 C# 操作端。";

    private static string PrintDisabledMessage() => "[print_disabled] " + PrintDisabledHint();

    private string? PrintBlockedReason()
    {
        if (Status is null)
        {
            return "还没有连接主程序（点「刷新」读取状态）。";
        }

        if (!_client.PrintEnabled)
        {
            return PrintDisabledHint();
        }

        if (SelectedTab is null)
        {
            return "先选中一个标签页。";
        }

        if (Status.Busy)
        {
            return "主程序正忙（打印或攒批中），等它空闲后再点「开始打印」。";
        }

        if (SelectedTab.Frozen)
        {
            return $"标签页 {SelectedTab.Tab} 已冻结（打印过的订单快照），不能重复打印。";
        }

        if (SelectedTab.Printing)
        {
            return $"标签页 {SelectedTab.Tab} 正在打印。";
        }

        if (SelectedTab.Files <= 0)
        {
            return "这个标签页里没有文件。";
        }

        if (SelectedTab.PagesUnknown)
        {
            return "还有文件没统计出页数，等页数出来再打印。";
        }

        return null;
    }

    private string BlockedPrintError()
    {
        if (Status is null)
        {
            return "[not_running] 还没有连接主程序，先点「刷新」。";
        }

        if (!_client.PrintEnabled)
        {
            return PrintDisabledMessage();
        }

        if (SelectedTab is null)
        {
            return "[not_found] 还没有选中标签页。";
        }

        if (Status.Busy)
        {
            return "[busy] 主程序正忙（打印或攒批中），等它空闲再打。";
        }

        if (SelectedTab.Frozen)
        {
            return $"[frozen] 标签页 {SelectedTab.Tab} 已冻结（打印过的订单快照），不能重复打印。";
        }

        if (SelectedTab.Printing)
        {
            return $"[busy] 标签页 {SelectedTab.Tab} 正在打印。";
        }

        if (SelectedTab.Files <= 0)
        {
            return "[empty] 这个标签页里没有文件。";
        }

        if (SelectedTab.PagesUnknown)
        {
            return "[pages_pending] 还有文件没统计出页数，等页数出来再打印。";
        }

        return "[invalid] 现在不能打印。";
    }

    private static string DescribePrintError(AgentException exception)
    {
        if (exception.Code == "unauthorized" || exception.HttpStatus == 401)
        {
            return $"[{exception.Code}] 令牌不对（agent_api.json 与主程序不一致；重开主程序会刷新）。";
        }

        var human = exception.Code switch
        {
            "frozen" => "这个标签页打印过/已冻结，不能重复打印（防止重复出纸）。",
            "busy" => "打印机或主程序还有任务在处理，等这一批结束再打。",
            "confirm_required" => "主程序没收到确认位（操作端必须显式确认才出纸）。",
            "pages_pending" => "还有文件在统计页数，等页数出来再打印。",
            "print_blocked" => "打印没有启动（主程序可能正忙或打印机不可用，去看主程序日志）。",
            "no_member" => "本机还没有成员，先在主程序里添加成员再打印。",
            AgentErrorCodes.PrintDisabled => PrintDisabledHint(),
            AgentErrorCodes.Timeout => "主程序在超时时间内没有响应（可能被对话框挡住或正在打印）。",
            AgentErrorCodes.NotRunning => "主程序未运行或已退出（连不上回环控制接口）。",
            "invalid" => "主程序认为参数不合法：" + exception.Message,
            _ => string.IsNullOrWhiteSpace(exception.Message) ? "主程序拒绝了这次打印。" : exception.Message,
        };

        return $"[{exception.Code}] {human}";
    }

    private void ClearErrorBar()
    {
        WriteErrorBlock.Text = string.Empty;
        WriteErrorBar.Visibility = Visibility.Collapsed;
    }

    private void ClearWriteError()
    {
        LastWriteError = null;
        ClearErrorBar();
    }

    private void ShowWriteError(string text, bool reloaded)
    {
        LastWriteError = text;
        WriteErrorBlock.Text = text;
        WriteErrorBar.Visibility = Visibility.Visible;
        SetWriteHint(
            reloaded
                ? "写操作没有生效；表格已重新从主程序读回真实值。"
                : "写操作没有发出请求（参数或当前状态不满足）。",
            warning: true);
        UpdateControlStates();
    }

    private void ShowPrintError(string text)
    {
        LastPrintError = text;
        WriteErrorBlock.Text = text;
        WriteErrorBar.Visibility = Visibility.Visible;
        SetPrintHint("打印没有开始；原因见上方错误条（不会自动重试）。", warning: true);
        UpdateControlStates();
    }

    private void SetWriteHint(string text, bool warning = false, bool success = false)
    {
        WriteHintBlock.Text = text;
        var key = warning ? "WarningBrush" : success ? "SuccessBrush" : "SubtleForegroundBrush";
        if (TryFindResource(key) is Brush brush)
        {
            WriteHintBlock.Foreground = brush;
        }
    }

    private void SetPrintHint(string text, bool warning = false, bool success = false)
    {
        PrintHintBlock.Text = text;
        var key = warning ? "WarningBrush" : success ? "SuccessBrush" : "SubtleForegroundBrush";
        if (TryFindResource(key) is Brush brush)
        {
            PrintHintBlock.Foreground = brush;
        }
    }

    private void SetTabHint(string text, bool warning = false, bool success = false)
    {
        TabEditHintBlock.Text = text;
        var key = warning ? "WarningBrush" : success ? "SuccessBrush" : "SubtleForegroundBrush";
        if (TryFindResource(key) is Brush brush)
        {
            TabEditHintBlock.Foreground = brush;
        }
    }

    private void UpdateControlStates()
    {
        UpdateWriteButtonStates();
        PrintButton.IsEnabled = CanPrint;
        AddFilesButton.IsEnabled = CanWrite;
        ApplyTabButton.IsEnabled = CanWrite;
        CreateTabButton.IsEnabled = Status is not null;
    }

    private void UpdateWriteControls()
    {
        UpdateControlStates();
        UpdateWriteHint(force: true);
        UpdatePrintHint(force: true);
    }

    private void UpdateWriteHint(bool force)
    {
        var reason = WriteBlockedReason();
        if (!force && string.Equals(reason, _lastWriteBlocked, StringComparison.Ordinal))
        {
            return;
        }

        _lastWriteBlocked = reason;
        if (reason is not null)
        {
            SetWriteHint(reason, warning: true);
        }
        else if (JobList.SelectedItem is not AgentJob)
        {
            SetWriteHint("先在文件列表里选中一行，再改份数/页码、删除或排序。");
        }
        else if (LastWriteError is null)
        {
            SetWriteHint("添加/删除/修改都只改主程序列表，不打印；每次写都会先弹确认框。");
        }
    }

    private void UpdatePrintHint(bool force)
    {
        var reason = PrintBlockedReason();
        if (!force && string.Equals(reason, _lastPrintBlocked, StringComparison.Ordinal))
        {
            return;
        }

        _lastPrintBlocked = reason;
        if (reason is not null)
        {
            SetPrintHint(reason, warning: true);
        }
        else if (LastPrintError is null)
        {
            SetPrintHint("打印闸门已开启：点「开始打印」会先弹确认框；打印会真的出纸，无法撤销。");
        }
    }

    private void UpdateWriteButtonStates()
    {
        var enabled = CanWrite && JobList.SelectedItem is AgentJob;
        ApplyEditButton.IsEnabled = enabled;
        RemoveButton.IsEnabled = enabled;
        MoveUpButton.IsEnabled = enabled;
        MoveDownButton.IsEnabled = enabled;
        MoveTopButton.IsEnabled = enabled;
    }

    /// <summary>写前确认：默认按钮必须是「取消」（回车/空格不能替人 confirm）。</summary>
    private bool ConfirmWrite(string action, string detail)
    {
        var answer = AppMessageBox.Show(
            this,
            $"确认{action}？\n\n{detail}\n\n只改主程序里的列表/设置，不会打印。",
            "请确认写操作",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        return answer == MessageBoxResult.OK;
    }

    private async Task RunWriteAsync(Func<Task<bool>> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ShowWriteError("[internal] 操作端内部错误：" + exception.Message, reloaded: false);
        }
    }

    private async Task RunPrintAsync(Func<Task<bool>> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ShowPrintError("[internal] 操作端内部错误：" + exception.Message);
        }
    }

    private static string Friendly(AgentException exception) => exception.Code switch
    {
        AgentErrorCodes.NotRunning =>
            "Python 主程序未运行，或控制接口未启用（找不到 agent_api.json / 端口连不上）。请先打开 HN打印工具。",
        AgentErrorCodes.Timeout => "主程序在超时时间内没有响应（可能被对话框挡住或正在打印）。",
        AgentErrorCodes.BadState => "agent_api.json 格式不对（主程序可能正在启动，稍后重试）。",
        "unauthorized" => "令牌不对（agent_api.json 与主程序不一致，重开主程序会刷新）。",
        "busy" => "主程序正忙，稍后再试。",
        "frozen" => "该标签页已冻结（打印过的订单快照）。",
        _ => exception.Message,
    };

    // ══════════════════════════════════════════════════════════════════
    // UI 事件（确认框只出现在这里）
    // ══════════════════════════════════════════════════════════════════

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshAsync().ConfigureAwait(true);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        finally
        {
            if (!_closed)
            {
                _pollTimer.Start();
            }
        }
    }

    private async void OnPollTick(object? sender, EventArgs e)
    {
        if (_closed)
        {
            return;
        }

        await PollOnceAsync().ConfigureAwait(true);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        // 关窗后不许再有请求：停表 + 摘掉 tick；in-flight 的那一拍由 _closed 兜住。
        _closed = true;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
    }

    private async void OnPrintClick(object sender, RoutedEventArgs e)
    {
        if (SelectedTab is not { } tab)
        {
            ShowPrintError("[not_found] 先在左边选中一个标签页。");
            return;
        }

        if (!CanPrint)
        {
            ShowPrintError(BlockedPrintError());
            return;
        }

        if (!ConfirmPrint(tab.Tab, tab.Files, tab.Pages))
        {
            return;
        }

        await RunPrintAsync(() => StartPrintAsync(tab.Tab, confirmed: true)).ConfigureAwait(true);
    }

    /// <summary>打印二次确认：默认按钮必须是「取消」；文案写清标签页/文件/页数与不可撤销。</summary>
    private bool ConfirmPrint(string tab, int files, int pages)
    {
        var answer = AppMessageBox.Show(
            this,
            "确认开始打印？\n\n"
            + $"标签页 {tab} / {files} 个文件 / {pages} 页\n\n"
            + "会真的出纸，而且无法撤销。",
            "请确认打印",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        return answer == MessageBoxResult.OK;
    }

    private async void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTabSelection)
        {
            return;
        }

        if (TabList.SelectedItem is AgentTabRow row)
        {
            await SelectTabAsync(row.Tab).ConfigureAwait(true);
        }
    }

    private void OnJobSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (JobList.SelectedItem is AgentJob job)
        {
            CopiesBox.Text = job.Copies.ToString();
            PageRangeBox.Text = job.PageRange;
            DisplayNameBox.Text = job.Name;
            var tab = SelectedTab?.Tab ?? "—";
            SelectedFileBlock.Text =
                $"选中行：标签页 {tab} · 第 {job.Index + 1} 个文件 {job.Name}"
                + $"（份数 {job.Copies}，页码范围 {DisplayRange(job.PageRange)}）";
        }
        else
        {
            SelectedFileBlock.Text = "选中行：未选中";
        }

        UpdateWriteControls();
    }

    private async void OnApplyEditClick(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedItem is not AgentJob job)
        {
            ShowWriteError("[not_found] 先在文件列表里选中一行。", reloaded: false);
            return;
        }

        if (!int.TryParse(CopiesBox.Text.Trim(), out var copies))
        {
            ShowWriteError("[invalid] 份数必须是 1~99 的整数。", reloaded: false);
            return;
        }

        var range = PageRangeBox.Text.Trim();
        if (!TryValidateEdit(copies, range, out var normalizedRange, out var validationError))
        {
            ShowWriteError(validationError!, reloaded: false);
            return;
        }

        var tab = SelectedTab?.Tab;
        if (string.IsNullOrEmpty(tab))
        {
            ShowWriteError("[not_found] 还没有选中标签页。", reloaded: false);
            return;
        }

        var displayName = DisplayNameBox.Text.Trim();
        var renameTo = !string.IsNullOrEmpty(displayName)
                       && !string.Equals(displayName, job.Name, StringComparison.Ordinal)
            ? displayName
            : null;

        var detail =
            $"标签页 {tab} / 文件 {job.Name}（第 {job.Index + 1} 个）\n"
            + $"份数：{job.Copies} → {copies}\n"
            + $"页码范围：{DisplayRange(job.PageRange)} → {DisplayRange(normalizedRange)}"
            + (renameTo is null ? string.Empty : $"\n显示名：{job.Name} → {renameTo}");
        if (!ConfirmWrite("应用修改", detail))
        {
            return;
        }

        await RunWriteAsync(() =>
                ApplyFileChangesAsync(job.Index, copies, normalizedRange, renameTo, confirmed: true))
            .ConfigureAwait(true);
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedItem is not AgentJob job)
        {
            ShowWriteError("[not_found] 先在文件列表里选中一行。", reloaded: false);
            return;
        }

        var tab = SelectedTab?.Tab;
        if (string.IsNullOrEmpty(tab))
        {
            ShowWriteError("[not_found] 还没有选中标签页。", reloaded: false);
            return;
        }

        var detail = $"标签页 {tab} / 文件 {job.Name}（第 {job.Index + 1} 个）\n将从列表里删除这一份文件。";
        if (!ConfirmWrite("删除文件", detail))
        {
            return;
        }

        await RunWriteAsync(() => RemoveFileAsync(job.Index, confirmed: true)).ConfigureAwait(true);
    }

    private async void OnCreateTabClick(object sender, RoutedEventArgs e)
    {
        if (Status is null)
        {
            ShowWriteError("[not_running] 还没有连接主程序，先点「刷新」。", reloaded: false);
            return;
        }

        if (!ConfirmWrite("新建标签页", "新建一个空标签页并切换过去（只改主程序列表，不打印）。"))
        {
            return;
        }

        await RunWriteAsync(() => CreateTabAsync(confirmed: true)).ConfigureAwait(true);
    }

    private async void OnApplyTabClick(object sender, RoutedEventArgs e)
    {
        if (SelectedTab is not { } tab)
        {
            ShowWriteError("[not_found] 先在左边选中一个标签页。", reloaded: false);
            return;
        }

        var urgency = UrgencyBox.Text.Trim();
        if (urgency.Length == 0)
        {
            ShowWriteError("[invalid] 加急不能为空：按主程序配置填写（例如 低/中/高）。", reloaded: false);
            return;
        }

        var remark = RemarkBox.Text;
        var detail =
            $"标签页 {tab.Tab}\n"
            + $"备注：{DisplayText(tab.Remark)} → {DisplayText(remark)}\n"
            + $"加急：{DisplayText(tab.Urgency)} → {DisplayText(urgency)}";
        if (!ConfirmWrite("应用标签页修改", detail))
        {
            return;
        }

        await RunWriteAsync(() => UpdateTabAsync(tab.Tab, remark, urgency, confirmed: true))
            .ConfigureAwait(true);
    }

    private async void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        if (SelectedTab is not { } tab)
        {
            ShowWriteError("[not_found] 先在左边选中一个标签页。", reloaded: false);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择要添加的文件",
            Multiselect = true,
            CheckFileExists = true,
            Filter = "支持的文件|*.pdf;*.doc;*.docx;*.wps;*.rtf;*.xls;*.xlsx;*.et;*.csv;"
                     + "*.txt;*.md;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp"
                     + "|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
        {
            return;
        }

        var paths = dialog.FileNames;
        var names = string.Join(
            "、",
            paths.Take(6).Select(path => System.IO.Path.GetFileName(path)));
        var more = paths.Length > 6 ? $" 等 {paths.Length} 个" : string.Empty;
        var detail =
            $"标签页 {tab.Tab} / 将添加 {paths.Length} 个文件：\n{names}{more}\n只改主程序列表，不打印。";
        if (!ConfirmWrite("添加文件", detail))
        {
            return;
        }

        await RunWriteAsync(() => AddFilesAsync(tab.Tab, paths, confirmed: true)).ConfigureAwait(true);
    }

    /// <summary>
    /// 攒批/队列只读窗：复用 <see cref="Hn.Desktop.Interaction.StackWindow"/>，不新增轮询，
    /// 只在打开/点它自己的「刷新」时发 stack.inspect / queue.inspect。弹窗路径需人工点一次。
    /// </summary>
    private void OnOpenStackClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using var gateway = EngineGateway.CreateDefault();
            var window = new Hn.Desktop.Interaction.StackWindow(gateway) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception exception)
        {
            AppMessageBox.Show(
                this,
                "打开攒批/队列窗失败：" + exception.Message,
                "攒批/队列（只读）",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void OnMoveUpClick(object sender, RoutedEventArgs e) =>
        await MoveFromUiAsync(-1).ConfigureAwait(true);

    private async void OnMoveDownClick(object sender, RoutedEventArgs e) =>
        await MoveFromUiAsync(1).ConfigureAwait(true);

    private async void OnMoveTopClick(object sender, RoutedEventArgs e) =>
        await MoveFromUiAsync(MoveToTopDelta).ConfigureAwait(true);

    private async Task MoveFromUiAsync(int delta)
    {
        if (JobList.SelectedItem is not AgentJob job)
        {
            ShowWriteError("[not_found] 先在文件列表里选中一行。", reloaded: false);
            return;
        }

        var tab = SelectedTab?.Tab;
        if (string.IsNullOrEmpty(tab))
        {
            ShowWriteError("[not_found] 还没有选中标签页。", reloaded: false);
            return;
        }

        var action = delta == MoveToTopDelta ? "置顶" : delta < 0 ? "上移一位" : "下移一位";
        var detail = $"标签页 {tab} / 文件 {job.Name}（当前第 {job.Index + 1} 个）\n把这一份{action}。";
        if (!ConfirmWrite(action, detail))
        {
            return;
        }

        await RunWriteAsync(() => MoveFileAsync(job.Index, delta, confirmed: true)).ConfigureAwait(true);
    }
}

/// <summary>标签页列表的显示行。</summary>
public sealed class AgentTabRow
{
    public AgentTabRow(AgentTabBrief brief)
    {
        Brief = brief;
    }

    public AgentTabBrief Brief { get; }

    public string Tab => Brief.Tab;

    public string FilesText => Brief.Files.ToString();

    public string PagesText => Brief.PagesUnknown ? $"{Brief.Pages}+" : Brief.Pages.ToString();

    public string CostText => $"¥{Brief.Cost:0.00}";

    public string StateText => Brief.Frozen
        ? "已冻结"
        : Brief.Printing
            ? "打印中"
            : "可编辑";

    public string OwnerText => string.IsNullOrWhiteSpace(Brief.OwnerName) ? "—" : Brief.OwnerName;
}
