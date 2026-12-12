using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Hn.Agent.Client;

namespace Hn.Desktop.Agent;

/// <summary>
/// 操作端（只读第一期）：连本机 Python 主程序的 agent API，显示状态、标签页与文件。
///
/// 这一期**没有任何写动作**：不打印、不改文件、不改标签页；所有数据只来自
/// <c>status</c> / <c>tabs_list</c> / <c>tabs_get</c>。连接失败只显示人话，不重试。
/// </summary>
public partial class AgentWindow : Window
{
    private readonly AgentClient _client;

    public AgentWindow(AgentClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        InitializeComponent();
        TabList.ItemsSource = Tabs;
        JobList.ItemsSource = Jobs;
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
    }

    public ObservableCollection<AgentTabRow> Tabs { get; } = new();

    public ObservableCollection<AgentJob> Jobs { get; } = new();

    public AgentStatus? Status { get; private set; }

    public AgentTabDetail? SelectedTab { get; private set; }

    public string? LastError { get; private set; }

    public bool Connected => Status is not null;

    public string HeaderText => HeaderBlock.Text;

    /// <summary>读一次 status + tabs_list；连不上只改文案，不弹异常。</summary>
    public async Task RefreshAsync()
    {
        try
        {
            Status = await _client.StatusAsync().ConfigureAwait(true);
            var tabs = await _client.TabsListAsync().ConfigureAwait(true);
            LastError = null;
            Apply(Status, tabs);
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
        }
    }

    /// <summary>读某个标签页的文件列表（只读）。</summary>
    public async Task SelectTabAsync(string tab)
    {
        try
        {
            SelectedTab = await _client.TabsGetAsync(tab).ConfigureAwait(true);
            LastError = null;
            Jobs.Clear();
            foreach (var job in SelectedTab.Jobs)
            {
                Jobs.Add(job);
            }

            JobsHeader.Text =
                $"文件（标签页 {SelectedTab.Tab}：{SelectedTab.Files} 个 / {SelectedTab.Pages} 页 / ¥{SelectedTab.Cost:0.00}）";
        }
        catch (AgentException exception)
        {
            LastError = $"[{exception.Code}] {exception.Message}";
            Jobs.Clear();
            JobsHeader.Text = "文件（读取失败）";
        }
    }

    /// <summary>自检用：按序号选中标签页并读文件。</summary>
    public async Task SelectTabAtAsync(int index)
    {
        if (index < 0 || index >= Tabs.Count)
        {
            return;
        }

        TabList.SelectedIndex = index;
        await SelectTabAsync(Tabs[index].Tab).ConfigureAwait(true);
    }

    private void Apply(AgentStatus status, AgentTabList list)
    {
        Tabs.Clear();
        foreach (var tab in list.Tabs)
        {
            Tabs.Add(new AgentTabRow(tab));
        }

        var port = _client.LastState?.Port;
        HeaderBlock.Text =
            $"已连接 v{status.Version}（pid {status.Pid}"
            + (port is > 0 ? $"，端口 {port}" : string.Empty)
            + $"）· {(status.Busy ? "忙碌" : "空闲")}"
            + $" · 攒批 {(status.StackMode ? "开" : "关")}"
            + (string.IsNullOrWhiteSpace(status.PrinterName) ? string.Empty : $" · {status.PrinterName}")
            + (status.CloudEnabled
                ? $" · 云端 {(status.CloudConnected ? "已连" : "未连")}"
                : string.Empty)
            + $" · 共 {list.Tabs.Count} 个标签页";

        if (Tabs.Count > 0)
        {
            TabList.SelectedIndex = 0;
        }
        else
        {
            SelectedTab = null;
            Jobs.Clear();
            JobsHeader.Text = "文件（主程序里还没有标签页）";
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

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshAsync().ConfigureAwait(true);
    }

    private async void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabList.SelectedItem is AgentTabRow row)
        {
            await SelectTabAsync(row.Tab).ConfigureAwait(true);
        }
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
