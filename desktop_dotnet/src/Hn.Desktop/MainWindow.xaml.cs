using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Batch;
using Hn.Desktop.Engine;
using Hn.Desktop.Themes;
using Hn.Engine.Client;

namespace Hn.Desktop;

/// <summary>
/// 一屏 UI：文件列表 / 选项 / 两趟预演 / 日志 / 状态栏。
///
/// 硬口径：
///   · 页序只来自引擎 <c>plan.duplex</c> 返回值，前端不配对、不排序、不补空白页；
///   · 不解析 PDF、不打印、不渲染、不写盘；页数只能手填并显式标「未接入（D2）」；
///   · 引擎缺失/崩溃/超时都映射成中文人话，界面不崩、不阻塞。
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxLogEntries = 50;

    private readonly EngineGateway _gateway;
    private bool _gatewayDisposed;

    public MainWindow() : this(EngineGateway.CreateDefault())
    {
    }

    public MainWindow(EngineGateway gateway)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        InitializeComponent();
        FileList.ItemsSource = Files;
        LogList.ItemsSource = Logs;
        StatusBlock.Text = "就绪：文件列表为空。引擎按需启动；「预演页序」只调引擎，不打印。";
        PushLog("启动：预演模式（无打印能力；契约 v1 只有 ping / plan.duplex / sheets.count / price.calc）");
        PushLog("页数：PDF 解析未接入（D2）；请在「页数」列手填后再预演。");
    }

    // ============================================================
    // 状态（--selftest 直接读写这些成员）
    // ============================================================

    public ObservableCollection<FileRow> Files { get; } = new();

    public ObservableCollection<string> Logs { get; } = new();

    public BatchOptions Options { get; } = new();

    public PlanDuplexResult? LastPlanResult { get; private set; }

    public PlanDuplexResult? LastFromPagesResult { get; private set; }

    public string? LastErrorText { get; private set; }

    /// <summary>"none" / "files" / "fromPages+files"。</summary>
    public string LastPreviewMode { get; private set; } = "none";

    public string FirstPassText => FirstPassBox.Text;

    public string SecondPassText => SecondPassBox.Text;

    public string SummaryText => SummaryBlock.Text;

    public string StatusText => StatusBlock.Text;

    internal EngineGateway Gateway => _gateway;

    // ============================================================
    // 文件列表操作（UI 与 selftest 共用）
    // ============================================================

    public void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var skipped = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path))
            {
                skipped++;
                continue;
            }

            if (Files.Any(row => string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }

            Files.Add(new FileRow(path));
            added++;
        }

        if (added > 0)
        {
            FileList.SelectedIndex = Files.Count - 1;
            PushLog($"已添加 {added} 个文件" + (skipped > 0 ? $"（跳过 {skipped} 个目录/重复项）" : string.Empty));
            ClearPreview("列表已变化：请重新预演。");
        }
        else if (skipped > 0)
        {
            PushLog($"没有新增文件（跳过 {skipped} 个目录/重复项）。");
        }
    }

    public bool MoveUp(int index)
    {
        if (index <= 0 || index >= Files.Count)
        {
            return false;
        }

        Files.Move(index, index - 1);
        FileList.SelectedIndex = index - 1;
        ClearPreview("排序已变化：请重新预演。");
        return true;
    }

    public bool MoveDown(int index)
    {
        if (index < 0 || index >= Files.Count - 1)
        {
            return false;
        }

        Files.Move(index, index + 1);
        FileList.SelectedIndex = index + 1;
        ClearPreview("排序已变化：请重新预演。");
        return true;
    }

    public void RemoveFileAt(int index)
    {
        if (index < 0 || index >= Files.Count)
        {
            return;
        }

        var label = Files[index].Label;
        Files.RemoveAt(index);
        if (Files.Count > 0)
        {
            FileList.SelectedIndex = Math.Min(index, Files.Count - 1);
        }

        PushLog($"已删除：{label}（剩余 {Files.Count} 行）");
        ClearPreview("列表已变化：请重新预演。");
    }

    // ============================================================
    // 请求组装 / 预演
    // ============================================================

    /// <summary>按当前选项组装整批 files 请求（不包含勾了「首页单面」的行）。</summary>
    public PlanDuplexRequest BuildPlanRequest() => PlanRequestBuilder.BuildForRows(Files.ToList(), Options);

    /// <summary>
    /// 跑「预演页序」：只调引擎 plan.duplex，并把返回值原样渲染；
    /// 有「首页单面」行时先走 fromPages 拿到引擎给的 filePlans，再原样回填批次请求。
    /// 任何失败都被捕获成人话文本（不抛给调用方、不崩界面）。
    /// </summary>
    public async Task RunPreviewAsync()
    {
        PreviewButton.IsEnabled = false;
        try
        {
            LastErrorText = null;
            LastPlanResult = null;
            LastFromPagesResult = null;
            LastPreviewMode = "none";
            SummaryBlock.Text = "预演中…（等待引擎返回）";

            var rows = Files.ToList();
            PlanRequestBuilder.ValidateOptions(Options);

            PlanDuplexRequest request;
            var simplexRows = rows.Where(row => row.FirstPageSimplex).ToList();
            if (simplexRows.Count > 1)
            {
                throw new PlanInputException("「首页单面」一次只支持 1 份文件（引擎 fromPages 是单文件入口）；请只勾一份。");
            }

            if (simplexRows.Count == 1)
            {
                var simplexRow = simplexRows[0];
                var fromPagesRequest = new PlanDuplexRequest
                {
                    FromPages = PlanRequestBuilder.BuildFromPages(simplexRow, Options),
                    Copies = 1,
                    First = Options.First,
                    ReverseSecond = Options.ReverseSecond,
                    SecondRotate180 = Options.SecondRotate180,
                };

                var fromPagesResult = await _gateway.PlanAsync(fromPagesRequest).ConfigureAwait(true);
                LastFromPagesResult = fromPagesResult;
                var filePlans = fromPagesResult.FilePlans;
                if (filePlans is null || filePlans.Count == 0)
                {
                    throw new InvalidOperationException("引擎 fromPages 没有返回 filePlans（封面拆单），无法继续预演。");
                }

                var specs = new List<PlanFileSpec>();
                foreach (var filePlan in filePlans)
                {
                    specs.Add(new PlanFileSpec
                    {
                        Label = filePlan.Label,
                        Pages = new List<int>(filePlan.Pages),
                        Duplex = filePlan.Duplex,
                        SecondRotate = filePlan.SecondRotate ?? PlanRequestBuilder.RotateSecondFor(Options),
                    });
                }

                foreach (var row in rows.Where(row => !ReferenceEquals(row, simplexRow)))
                {
                    specs.AddRange(PlanRequestBuilder.BuildFileSpecs(row, Options));
                }

                request = new PlanDuplexRequest
                {
                    Files = specs,
                    Copies = Options.Copies,
                    First = Options.First,
                    ReverseSecond = Options.ReverseSecond,
                    SecondRotate180 = Options.SecondRotate180,
                };
                LastPreviewMode = "fromPages+files";
                PushLog($"封面拆单：fromPages 返回 filePlans {filePlans.Count} 条（引擎），已原样回填批次请求（前端未改页序）。");
            }
            else
            {
                request = BuildPlanRequest();
                LastPreviewMode = "files";
            }

            var result = await _gateway.PlanAsync(request).ConfigureAwait(true);
            LastPlanResult = result;
            RenderPlan(result);
            StatusBlock.Text =
                $"预演完成：张数 {result.SheetCount}（引擎返回），第 1 趟 {result.FirstPass.Count} 槽 / 第 2 趟 {result.SecondPass.Count} 槽。";
            PushLog($"预演完成：sheetCount={result.SheetCount} firstPass={result.FirstPass.Count} secondPass={result.SecondPass.Count}（引擎 plan.duplex）");
            foreach (var note in result.Notes)
            {
                PushLog("引擎提示：" + note);
            }
        }
        catch (Exception exception)
        {
            LastErrorText = UiErrorText.Describe(exception);
            LastPlanResult = null;
            FirstPassBox.Text = string.Empty;
            SecondPassBox.Text = string.Empty;
            SummaryBlock.Text = LastErrorText;
            StatusBlock.Text = "预演失败：已显示中文错误（保留原始 code），界面可继续操作，不会崩、不会挂死。";
            PushLog(LastErrorText);
        }
        finally
        {
            PreviewButton.IsEnabled = true;
        }
    }

    private void RenderPlan(PlanDuplexResult result)
    {
        FirstPassBox.Text = RenderPass("第 1 趟", result.FirstPass);
        SecondPassBox.Text = RenderPass("第 2 趟", result.SecondPass);

        var summary = new StringBuilder();
        summary.AppendLine(
            $"张数：{result.SheetCount} ｜ 第 1 趟空白占位：{result.BlankSlotsFirst} ｜ 第 2 趟空白占位：{result.BlankSlotsSecond}");
        summary.AppendLine(
            $"份数：{result.Copies} ｜ 首页约定：{result.First} ｜ 第 2 趟逆序：{(result.ReverseSecond ? "是" : "否")}");
        summary.Append("数据来源：引擎 plan.duplex 返回值（前端未参与页序计算）");
        if (LastFromPagesResult?.FilePlans is { } filePlans)
        {
            summary.Append($"；fromPages 拆单 filePlans：{filePlans.Count} 条（引擎返回）");
        }

        if (result.Notes.Count > 0)
        {
            summary.AppendLine();
            summary.AppendLine("引擎 notes：");
            foreach (var note in result.Notes)
            {
                summary.AppendLine("· " + note);
            }
        }

        SummaryBlock.Text = summary.ToString();
    }

    private static string RenderPass(string title, IReadOnlyList<PassSlot> slots)
    {
        var text = new StringBuilder();
        text.AppendLine($"{title}（引擎返回值）：共 {slots.Count} 槽");
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var page = slot.Page is int value ? $"第 {value} 页" : "空白占位";
            var rotate = slot.Rot ? "｜第 2 面旋转 180°" : string.Empty;
            text.AppendLine($"槽 {i + 1}：{page}｜纸 {slot.Sheet + 1}{rotate}｜{slot.Label}");
        }

        return text.ToString();
    }

    private void ClearPreview(string summary)
    {
        LastPlanResult = null;
        LastFromPagesResult = null;
        LastErrorText = null;
        FirstPassBox.Text = string.Empty;
        SecondPassBox.Text = string.Empty;
        SummaryBlock.Text = summary;
    }

    // ============================================================
    // 日志 / 状态
    // ============================================================

    public void PushLog(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {message}";
        Logs.Add(line);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }

        if (LogList is not null && LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }
    }

    // ============================================================
    // 事件处理
    // ============================================================

    private void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加文件（本轮不解析 PDF）",
            Filter = "PDF 文件|*.pdf|所有文件|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            AddPaths(dialog.FileNames);
        }
    }

    private void OnRemoveFilesClick(object sender, RoutedEventArgs e)
    {
        var selected = FileList.SelectedItems.Cast<FileRow>().ToList();
        if (selected.Count == 0)
        {
            PushLog("删除：请先选中至少一行。");
            return;
        }

        foreach (var row in selected)
        {
            RemoveFileAt(Files.IndexOf(row));
        }
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (!MoveUp(FileList.SelectedIndex))
        {
            PushLog("上移：请先选中一行（且不在首位）。");
        }
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (!MoveDown(FileList.SelectedIndex))
        {
            PushLog("下移：请先选中一行（且不在末位）。");
        }
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            AddPaths(paths);
        }

        e.Handled = true;
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        await RunPreviewAsync();
    }

    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        var name = ThemeManager.Toggle(Application.Current);
        ThemeButton.Content = ThemeManager.IsDark ? "切到浅色" : "切到深色";
        PushLog($"主题：{name}（token 切换，仅颜色/字体/间距）");
    }

    private void OnBatchDuplexChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox)
        {
            Options.BatchDuplex = checkBox.IsChecked != false;
        }
    }

    private void OnBatchCopiesChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        var valid = int.TryParse(box.Text.Trim(), out var copies) && copies is >= 1 and <= 1000;
        Options.CopiesInputValid = valid;
        if (valid)
        {
            Options.Copies = copies;
        }
    }

    private void OnFirstOddChecked(object sender, RoutedEventArgs e) => Options.First = BatchOptions.FirstOdd;

    private void OnFirstEvenChecked(object sender, RoutedEventArgs e) => Options.First = BatchOptions.FirstEven;

    private void OnBindingLongChecked(object sender, RoutedEventArgs e) => Options.Binding = BatchOptions.BindLongEdge;

    private void OnBindingShortChecked(object sender, RoutedEventArgs e) => Options.Binding = BatchOptions.BindShortEdge;

    // ============================================================
    // 释放（--selftest 无头路径也复用）
    // ============================================================

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        DisposeForSelfTest();
    }

    /// <summary>释放引擎子进程（杀整棵进程树；不留孤儿 python）。</summary>
    public void DisposeForSelfTest()
    {
        if (_gatewayDisposed)
        {
            return;
        }

        _gatewayDisposed = true;
        _gateway.Dispose();
    }
}
