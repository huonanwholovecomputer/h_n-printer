using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Hn.Desktop.Batch;
using Hn.Desktop.Interaction;

namespace Hn.Desktop;

/// <summary>
/// 阶段 3 高频操作：全局快捷键（I-1）与文件表格右键菜单（I-2）。
/// 输入控件获焦时放行普通编辑键（复制/粘贴/撤销/方向键仍归文本框/下拉框）。
/// </summary>
public partial class MainWindow
{
    private sealed record FileUndoEntry(MainTab Tab, bool WasAdd, int Index, IReadOnlyList<FileRow> Rows, DateTime At);

    private readonly List<FileUndoEntry> _undoFileOps = new();
    private readonly List<FileUndoEntry> _redoFileOps = new();
    private int _bundleSequence;

    // ============================================================
    // 撤销 / 重做（5 分钟内增删文件）
    // ============================================================

    private void RecordFileAddUndo(MainTab tab, int index, IReadOnlyList<FileRow> rows)
    {
        if (rows.Count == 0) return;
        _undoFileOps.Add(new FileUndoEntry(tab, true, index, rows.ToList(), DateTime.Now));
        _redoFileOps.Clear();
        if (_undoFileOps.Count > 100) _undoFileOps.RemoveAt(0);
    }

    private void RecordFileRemoveUndo(MainTab tab, int index, IReadOnlyList<FileRow> rows)
    {
        if (rows.Count == 0) return;
        _undoFileOps.Add(new FileUndoEntry(tab, false, index, rows.ToList(), DateTime.Now));
        _redoFileOps.Clear();
        if (_undoFileOps.Count > 100) _undoFileOps.RemoveAt(0);
    }

    private static void PruneExpired(List<FileUndoEntry> entries)
    {
        var cutoff = DateTime.Now.AddMinutes(-5);
        entries.RemoveAll(entry => entry.At < cutoff);
    }

    internal void UndoFileOperation()
    {
        PruneExpired(_undoFileOps);
        if (_undoFileOps.Count == 0)
        {
            StatusBlock.Text = "没有可撤销的增删操作（仅保留 5 分钟内的添加/删除）。";
            return;
        }

        var entry = _undoFileOps[^1];
        _undoFileOps.RemoveAt(_undoFileOps.Count - 1);
        ApplyFileUndoEntry(entry, reverse: true);
        _redoFileOps.Add(entry);
    }

    internal void RedoFileOperation()
    {
        PruneExpired(_redoFileOps);
        if (_redoFileOps.Count == 0)
        {
            StatusBlock.Text = "没有可重做的增删操作。";
            return;
        }

        var entry = _redoFileOps[^1];
        _redoFileOps.RemoveAt(_redoFileOps.Count - 1);
        ApplyFileUndoEntry(entry, reverse: false);
        _undoFileOps.Add(entry);
    }

    private void ApplyFileUndoEntry(FileUndoEntry entry, bool reverse)
    {
        if (!_tabs.Contains(entry.Tab))
        {
            StatusBlock.Text = "对应标签页已关闭，无法撤销/重做该操作。";
            return;
        }

        if (entry.Tab.IsFrozen)
        {
            StatusBlock.Text = "对应标签页已完成并冻结（只读），不能撤销/重做增删操作。";
            return;
        }

        AttachTab(entry.Tab);
        // WasAdd=true 表示这一步正向是「添加」；撤销时取反、重做时同向。
        var applyAdd = reverse ? !entry.WasAdd : entry.WasAdd;
        if (!applyAdd)
        {
            foreach (var row in entry.Rows)
            {
                entry.Tab.Files.Remove(row);
                _rowCloudTasks.Remove(row);
            }

            StatusBlock.Text = $"{(reverse ? "已撤销添加": "已重做删除")}：移除 {entry.Rows.Count} 个文件。";
        }
        else
        {
            var index = Math.Clamp(entry.Index, 0, entry.Tab.Files.Count);
            foreach (var row in entry.Rows)
            {
                entry.Tab.Files.Insert(Math.Min(index, entry.Tab.Files.Count), row);
                index++;
            }

            StatusBlock.Text = $"{(reverse ? "已恢复": "已重做添加")} {entry.Rows.Count} 个文件。";
        }

        ClearPreview("列表已变化：请重新添加并预演。");
        PushLog("↩ " + StatusBlock.Text);
    }

    // ============================================================
    // 删除 / 移动块
    // ============================================================

    private int SelectedFileCount() => FileList.SelectedItems?.Count ?? 0;

    private List<int> SelectedIndices()
    {
        var indices = new List<int>();
        if (FileList.SelectedItems is null) return indices;
        for (var i = 0; i < Files.Count; i++)
        {
            if (FileList.SelectedItems.Contains(Files[i])) indices.Add(i);
        }

        return indices;
    }

    private void RemoveSelectedFiles()
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能删除文件。";
            return;
        }

        var indices = SelectedIndices();
        if (indices.Count == 0)
        {
            StatusBlock.Text = "请先在文件表格里选中要删除的行。";
            return;
        }

        for (var i = indices.Count - 1; i >= 0; i--)
        {
            RemoveFileAt(indices[i]);
        }

        StatusBlock.Text = $"已删除 {indices.Count} 个文件（Ctrl+Z 可撤销）。";
    }

    /// <summary>上移/下移选中块 1 行（Ctrl+↑/↓ 与右键菜单共用；整块保持内部顺序）。</summary>
    internal bool MoveSelectedBlock(int direction)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能调整排序。";
            return false;
        }

        var indices = SelectedIndices();
        if (indices.Count == 0) return false;
        var first = indices[0];
        var last = indices[^1];
        if (direction < 0)
        {
            if (first <= 0) return false;
            Files.Move(first - 1, last);
        }
        else if (direction > 0)
        {
            if (last >= Files.Count - 1) return false;
            Files.Move(last + 1, first);
        }
        else
        {
            return false;
        }

        var shift = direction < 0 ? -1 : 1;
        SelectFileRange(first + shift, last + shift);
        ClearPreview("排序已变化：请重新预演。");
        StatusBlock.Text = $"已{(direction < 0 ? "上移": "下移")} {indices.Count} 个文件。";
        return true;
    }

    private void MoveSelectedBlockTo(bool top)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能调整排序。";
            return;
        }

        var indices = SelectedIndices();
        if (indices.Count == 0) return;
        var first = indices[0];
        var last = indices[^1];
        var blockCount = last - first + 1;
        if (top)
        {
            if (first == 0) return;
            for (var i = 0; i < blockCount; i++) Files.Move(first + i, i);
            SelectFileRange(0, blockCount - 1);
            StatusBlock.Text = $"已将 {blockCount} 个文件移到顶部。";
        }
        else
        {
            if (last == Files.Count - 1) return;
            var tail = Files.Count - last - 1;
            for (var i = 0; i < tail; i++) Files.Move(first, Files.Count - 1);
            SelectFileRange(Files.Count - blockCount, Files.Count - 1);
            StatusBlock.Text = $"已将 {blockCount} 个文件移到底部。";
        }

        ClearPreview("排序已变化：请重新预演。");
    }

    private void SelectFileRange(int from, int to)
    {
        FileList.UnselectAll();
        for (var i = Math.Max(0, from); i <= Math.Min(Files.Count - 1, to); i++)
        {
            FileList.SelectedItems.Add(Files[i]);
        }
    }

    // ============================================================
    // 剪贴板粘贴 / 复制计费明细 / 标签页切换
    // ============================================================

    private async void PasteFilesFromClipboard()
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能粘贴添加文件。";
            return;
        }

        var paths = new List<string>();
        try
        {
            foreach (string? path in Clipboard.GetFileDropList())
            {
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(path!);
            }

            if (paths.Count == 0)
            {
                var text = Clipboard.GetText() ?? "";
                foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (File.Exists(line) || Directory.Exists(line)) paths.Add(line);
                }
            }
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusBlock.Text = "读取剪贴板失败：" + exception.Message;
            return;
        }

        if (paths.Count == 0)
        {
            StatusBlock.Text = "剪贴板里没有可添加的文件（请先复制文件或粘贴文件路径）。";
            return;
        }

        await AddPathsAsync(paths).ConfigureAwait(true);
    }

    private async Task<bool> CopyPriceDetailToClipboardAsync()
    {
        var blocked = PriceCopyBlockMessage("复制计费明细", _activeTab.Files);
        if (blocked.Length == 0) blocked = ValidateMemberGate(_activeTab, "复制计费明细");
        if (blocked.Length > 0)
        {
            StatusBlock.Text = blocked;
            PushLog("复制计费明细被拦截：" + blocked);
            return false;
        }

        await EnsureTabOrderNumberAsync(_activeTab).ConfigureAwait(true);
        RefreshTotals();
        var text = string.IsNullOrWhiteSpace(_activeTab.OrderNumber)
            ? (_priceDetailSnapshot ?? "")
            : $"订单号：{_activeTab.OrderNumber}\n{_priceDetailSnapshot ?? ""}";
        try
        {
            Clipboard.SetText(text);
            StatusBlock.Text = $"已复制计费明细（{_activeTab.OrderNumber}）。";
            PushLog($"已复制计费明细（订单号：{_activeTab.OrderNumber}）。");
            return true;
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusBlock.Text = "复制失败（剪贴板被占用）：" + exception.Message;
            return false;
        }
    }

    private void CopyPriceDetailToClipboard() => _ = CopyPriceDetailToClipboardAsync();

    private void SwitchTabByDelta(int delta)
    {
        if (_tabs.Count <= 1)
        {
            StatusBlock.Text = "只有一个标签页；点「+」或 Ctrl+T 新建。";
            return;
        }

        var index = (_tabs.IndexOf(_activeTab) + delta + _tabs.Count) % _tabs.Count;
        AttachTab(_tabs[index]);
        StatusBlock.Text = $"已切换到 {_activeTab.DisplayTitle}。";
    }

    // ============================================================
    // 全局快捷键（I-1）
    // ============================================================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var mods = Keyboard.Modifiers;
        var ctrl = (mods & ModifierKeys.Control) != 0;
        var shift = (mods & ModifierKeys.Shift) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var focused = Keyboard.FocusedElement;
        var textEditing = focused is System.Windows.Controls.Primitives.TextBoxBase or ComboBox or PasswordBox or MenuItem;

        if (ctrl && key == Key.Enter)
        {
            e.Handled = true;
            OnStartPrintClick(this, new RoutedEventArgs());
            return;
        }

        if (ctrl && key == Key.T)
        {
            e.Handled = true;
            if (shift) OnTabManagerClick(this, new RoutedEventArgs());
            else CreateAndActivateTab();
            return;
        }

        if (ctrl && key == Key.N)
        {
            e.Handled = true;
            CreateAndActivateTab();
            return;
        }

        if (ctrl && key == Key.W)
        {
            e.Handled = true;
            OnRemoveTabClick(this, new RoutedEventArgs());
            return;
        }

        if (ctrl && key == Key.O)
        {
            e.Handled = true;
            OnAddFilesClick(this, new RoutedEventArgs());
            return;
        }

        if (ctrl && (mods & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract)
        {
            e.Handled = true;
            var delta = key is Key.OemPlus or Key.Add ? 1 : -1;
            AdjustSelectedCopiesFromShortcut(delta);
            return;
        }

        if (textEditing)
        {
            return;
        }

        // Python verify_open_and_copies_shortcut.py：表格获焦时回车打开选中的全部文件（等同双击，原件优先），
        // Ctrl+Enter 已在上面分流到开始打印；不在输入框/下拉框里抢回车。
        if (key == Key.Enter && (mods & (ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Windows)) == 0
            && FileList.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            OpenSelectedFilesDefault();
            return;
        }

        switch (key)
        {
            case Key.C when ctrl && shift:
                e.Handled = true;
                CopyPriceDetailToClipboard();
                break;
            case Key.C when ctrl:
                e.Handled = true;
                OnCopyPriceClick(this, new RoutedEventArgs());
                break;
            case Key.V when ctrl:
                e.Handled = true;
                PasteFilesFromClipboard();
                break;
            case Key.Delete:
            case Key.D when ctrl:
                e.Handled = true;
                RemoveSelectedFiles();
                break;
            case Key.Z when ctrl:
                e.Handled = true;
                UndoFileOperation();
                break;
            case Key.Y when ctrl:
                e.Handled = true;
                RedoFileOperation();
                break;
            case Key.Left:
                e.Handled = true;
                SwitchTabByDelta(-1);
                break;
            case Key.Right:
                e.Handled = true;
                SwitchTabByDelta(1);
                break;
            case Key.Up when ctrl:
                e.Handled = true;
                MoveSelectedBlock(-1);
                break;
            case Key.Down when ctrl:
                e.Handled = true;
                MoveSelectedBlock(1);
                break;
        }
    }

    private void OnShortcutsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutsDialog { Owner = this };
        dialog.ShowDialog();
    }

    // ============================================================
    // 表格右键菜单（I-2）
    // ============================================================

    private void OnFileListPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        DataGridRow? row = null;
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is DataGridRow found)
            {
                row = found;
                break;
            }
        }

        if (row?.Item is FileRow item && !FileList.SelectedItems.Contains(item))
        {
            FileList.UnselectAll();
            FileList.SelectedItems.Add(item);
        }
    }

    private bool CanPasteFiles()
    {
        try
        {
            if (Clipboard.ContainsFileDropList()) return true;
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText() ?? "";
                foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (File.Exists(line) || Directory.Exists(line)) return true;
                }
            }
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
        }
        return false;
    }

    private void OnFileListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var indices = SelectedIndices();
        var has = indices.Count > 0;
        var itemVis = has ? Visibility.Visible : Visibility.Collapsed;

        // 对齐 Python _build_table_context_menu：列表为空/未选中任何行时，右键菜单仅展示「粘贴」。
        CtxMoveUp.Visibility = itemVis;
        CtxMoveDown.Visibility = itemVis;
        CtxMoveTop.Visibility = itemVis;
        CtxMoveBottom.Visibility = itemVis;
        CtxSep1.Visibility = itemVis;
        CtxBundle.Visibility = itemVis;
        CtxUnbundle.Visibility = itemVis;
        CtxSep2.Visibility = itemVis;
        CtxRemove.Visibility = itemVis;
        CtxAddToNewTab.Visibility = itemVis;
        CtxSep3.Visibility = itemVis;
        CtxToggleBlankTail.Visibility = itemVis;
        CtxReconvert.Visibility = itemVis;
        CtxFontHelp.Visibility = itemVis;
        CtxPasteSep.Visibility = itemVis;
        CtxPaste.Visibility = Visibility.Visible;
        CtxPaste.IsEnabled = !_activeTab.IsFrozen && CanPasteFiles();

        if (!has) return;

        var first = indices[0];
        var last = indices[^1];
        var selectedRows = SelectedRows();
        var editable = !_activeTab.IsFrozen;
        CtxMoveUp.IsEnabled = editable && first > 0;
        CtxMoveDown.IsEnabled = editable && last < Files.Count - 1;
        CtxMoveTop.IsEnabled = CtxMoveUp.IsEnabled;
        CtxMoveBottom.IsEnabled = CtxMoveDown.IsEnabled;
        CtxBundle.IsEnabled = editable && selectedRows.Count >= 2;
        CtxUnbundle.IsEnabled = editable && selectedRows.Any(r => r.BundleId.Length > 0);
        CtxRemove.IsEnabled = editable;
        CtxAddToNewTab.IsEnabled = _activeTab.IsFrozen;
        CtxReconvert.IsEnabled = editable;
        CtxToggleBlankTail.IsEnabled = editable;
        CtxToggleBlankTail.Header = selectedRows[0].BlankTailExclude ? "恢复末尾空白页": "排除末尾空白页";
    }

    private void OnCtxPasteClick(object sender, RoutedEventArgs e) => PasteFilesFromClipboard();

    private void OnCtxMoveUpClick(object sender, RoutedEventArgs e) => MoveSelectedBlock(-1);

    private void OnCtxMoveDownClick(object sender, RoutedEventArgs e) => MoveSelectedBlock(1);

    private void OnCtxMoveTopClick(object sender, RoutedEventArgs e) => MoveSelectedBlockTo(top: true);

    private void OnCtxMoveBottomClick(object sender, RoutedEventArgs e) => MoveSelectedBlockTo(top: false);

    private void OnCtxRemoveClick(object sender, RoutedEventArgs e) => RemoveSelectedFiles();

    private void OnCtxBundleClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen) return;
        var rows = SelectedRows();
        if (rows.Count < 2)
        {
            StatusBlock.Text = "请至少选中 2 个文件再捆绑成集合。";
            return;
        }
        var id = $"GRP-{DateTime.Now:HHmmss}-{++_bundleSequence:00}";
        foreach (var row in rows) row.BundleId = id;
        StatusBlock.Text = $"已将 {rows.Count} 个文件捆绑成集合 {id}。";
        PushLog($"捆绑集合 {id}：{rows.Count} 个文件。");
    }

    private void OnCtxUnbundleClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen) return;
        var rows = SelectedRows();
        var bundleIds = rows.Where(r => r.BundleId.Length > 0).Select(r => r.BundleId).ToHashSet(StringComparer.Ordinal);
        foreach (var row in Files.Where(r => bundleIds.Contains(r.BundleId))) row.BundleId = "";
        foreach (var row in rows) row.BundleId = "";
        if (rows.Count > 0)
        {
            StatusBlock.Text = $"已解除 {rows.Count} 个文件所属的集合捆绑。";
            PushLog($"解绑集合：{rows.Count} 个文件。");
        }
    }

    private void OnCtxAddToNewTabClick(object sender, RoutedEventArgs e)
    {
        if (!_activeTab.IsFrozen)
        {
            StatusBlock.Text = "只有已完成冻结的标签页才能把文件「添加到新标签页」。";
            return;
        }

        var sources = SelectedRows();
        if (sources.Count == 0) return;
        var tab = AddTabModel();
        AttachTab(tab);
        foreach (var source in sources)
        {
            tab.Files.Add(CloneRowForTab(source));
        }

        StatusBlock.Text = $"已把 {sources.Count} 个文件添加到新标签页 {tab.DisplayTitle}（可继续补打/调整）。";
        PushLog($"从冻结页复制 {sources.Count} 个文件到新标签页 {tab.DisplayTitle}。");
    }

    internal FileRow CloneRowForTab(FileRow source)
    {
        var copy = new FileRow(source.Path, source.StagedPath)
        {
            AgentDuplex = source.AgentDuplex,
            AgentDuplexMode = source.AgentDuplexMode,
            AgentDpi = source.AgentDpi,
            AgentEngine = source.AgentEngine,
            AgentImageOrientation = source.AgentImageOrientation,
            AgentMdEngine = source.AgentMdEngine,
            AgentXlsxOptionsJson = source.AgentXlsxOptionsJson,
            AgentPptOptionsJson = source.AgentPptOptionsJson,
            AgentRemark = source.AgentRemark,
            CopiesText = source.CopiesText,
            PageRange = source.PageRange,
            FirstPageSimplex = source.FirstPageSimplex,
            SimplexPages = source.SimplexPages,
            ColorMode = source.EffectiveColorMode,
            PagesPerSheet = source.EffectivePagesPerSheet,
            Collate = source.EffectiveCollate,
            BlankTailExclude = source.BlankTailExclude,
        };
        if (source.PageCount is int pages && pages > 0) copy.ApplyInspect(pages, source.LandscapePages);
        copy.CopyPptConversionStateFrom(source);
        // 严禁把原 _rowCloudTasks[source] 复制给新标签页副本（避免补打新页篡改/串单到原云端订单）！
        if (_convertedPreview.TryGetValue(source, out var pdf)) _convertedPreview[copy] = pdf;
        return copy;
    }

    private async void OnCtxToggleBlankTailClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen) return;
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var next = !rows[0].BlankTailExclude;
        await ApplyBlankTailExcludeAsync(rows, next).ConfigureAwait(true);
    }

    private async void OnCtxReconvertClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen) return;
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        await ReconvertRowsAsync(rows).ConfigureAwait(true);
    }

    private void OnCtxFontHelpClick(object sender, RoutedEventArgs e)
    {
        var row = SelectedRows().FirstOrDefault();
        if (row is null)
        {
            StatusBlock.Text = "请先选中一个文件再查看字体缺失详情。";
            return;
        }

        var dialog = new FontHelpDialog(
            row,
            openCloudFonts: () => Dispatcher.BeginInvoke(new Action(() => OnCloudFontsClick(this, new RoutedEventArgs()))))
        { Owner = this };
        dialog.ShowDialog();
    }

    // ============================================================
    // 表格内部拖拽排序 / 双击打开原文件（I-2 收尾）
    // ============================================================

    private const string InternalDragFormat = "Hn.Desktop.FileRowDrag";
    private Point _dragStartPoint;
    private FileRow? _dragCandidate;
    private List<FileRow> _dragRowsSnapshot = new();
    // 鼠标拖动选择（对齐 Python QTableWidget.ExtendedSelection + 自认拖动排序手势）：
    //   · 未选中行 / 空白区按住拖动 = 拖选（连续行或空白区框选），不触发排序；
    //   · 只有按在「已选中行」上再移动才进入内部拖拽排序（多选整块一起搬）。
    private int _selectionAnchorIndex = -1;
    private Point _selectionDragStart;
    private bool _selectionDragActive;
    private bool _selectionDragCaptured;

    private Point _marqueeStart;
    private bool _marqueeCandidate;
    private bool _marqueeActive;
    private List<FileRow> _marqueeBaseSelection = new();
    private AdornerLayer? _marqueeLayer;
    private SelectionMarqueeAdorner? _marqueeAdorner;

    private static DataGridRow? FindGridRow(DependencyObject? source)
    {
        return FindVisualAncestor<DataGridRow>(source);
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is T match) return match;
        }

        return null;
    }

    private sealed class SelectionMarqueeAdorner : Adorner
    {
        public SelectionMarqueeAdorner(UIElement adorned) : base(adorned)
        {
            IsHitTestVisible = false;
        }

        public Rect Marquee { get; set; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (Marquee.Width <= 0 || Marquee.Height <= 0) return;
            var bounds = new Rect(0, 0, AdornedElement.RenderSize.Width, AdornedElement.RenderSize.Height);
            drawingContext.PushClip(new RectangleGeometry(bounds));
            var accent = (Application.Current?.TryFindResource("AccentBrush") as SolidColorBrush)?.Color
                ?? Color.FromRgb(0x25, 0x63, 0xEB);
            var fill = new SolidColorBrush(Color.FromArgb(42, accent.R, accent.G, accent.B));
            fill.Freeze();
            var pen = new Pen(new SolidColorBrush(accent), 1);
            pen.Freeze();
            drawingContext.DrawRectangle(fill, pen, Marquee);
            drawingContext.Pop();
        }
    }

    private void OnFileListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ResetSelectionGesture(removeMarquee: true);
        var source = e.OriginalSource as DependencyObject;
        var position = e.GetPosition(FileList);
        if (FindGridRow(source) is { Item: FileRow row } gridRow)
        {
            var index = Files.IndexOf(row);
            var alreadySelected = FileList.SelectedItems.Contains(row);
            var modifiers = Keyboard.Modifiers;
            if (alreadySelected && (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            {
                // 对齐 Python：按在已选中行上才能拖整块排序；移动超过阈值前不动选区。
                _dragCandidate = row;
                _dragStartPoint = position;
                // 像 Python 的 _selected_rows() 一样在按下时定格整片选区，后续原生选区的变化不能缩水拖拽牌。
                _dragRowsSnapshot = SelectedRows()
                    .Where(Files.Contains)
                    .OrderBy(FileList.Items.IndexOf)
                    .ToList();
                _selectionAnchorIndex = -1;
            }
            else if (index >= 0 && (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            {
                // 未选中行起拖 = 连续多选（按 DataGrid 常规点选先落第一行，MouseMove 再扩到光标行）。
                _selectionAnchorIndex = index;
                _selectionDragStart = position;
            }
        }
        else if (!IsBlockedEmptyAreaSource(source))
        {
            // 空白区域起拖 = 框选矩形穿过的行（Ctrl 拖动在原有选区上追加）。
            _marqueeCandidate = true;
            _marqueeStart = position;
            _marqueeBaseSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? SelectedRows() : new List<FileRow>();
        }
    }

    /// <summary>列头/滚动条/滑块/行本身不是空白框选起点。</summary>
    private static bool IsBlockedEmptyAreaSource(DependencyObject? source)
    {
        if (source is null) return true;
        return FindVisualAncestor<DataGridColumnHeader>(source) is not null
            || FindVisualAncestor<ScrollBar>(source) is not null
            || FindVisualAncestor<Thumb>(source) is not null
            || FindVisualAncestor<DataGridRow>(source) is not null;
    }

    private void OnFileListMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(FileList);
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_selectionDragActive || _marqueeActive) ResetSelectionGesture(removeMarquee: true);
            return;
        }

        if (_selectionAnchorIndex >= 0)
        {
            if (!_selectionDragActive && !ExceededDragThreshold(position, _selectionDragStart)) return;
            if (!_selectionDragActive)
            {
                _selectionDragActive = true;
                if (FileList.CaptureMouse()) _selectionDragCaptured = true;
            }

            var targetIndex = RowIndexAtPoint(position);
            if (targetIndex >= 0)
            {
                var from = Math.Min(_selectionAnchorIndex, targetIndex);
                var to = Math.Max(_selectionAnchorIndex, targetIndex);
                SelectFileRange(from, to);
            }

            e.Handled = true;
            return;
        }

        if (_marqueeCandidate)
        {
            if (!_marqueeActive && !ExceededDragThreshold(position, _marqueeStart)) return;
            if (!_marqueeActive)
            {
                _marqueeActive = true;
                if (FileList.CaptureMouse()) _selectionDragCaptured = true;
                _marqueeLayer = AdornerLayer.GetAdornerLayer(FileList);
                if (_marqueeLayer is not null)
                {
                    _marqueeAdorner = new SelectionMarqueeAdorner(FileList);
                    _marqueeLayer.Add(_marqueeAdorner);
                }
            }

            // 捕获鼠标期间光标可移到列头/右侧面板/日志/窗口外：选框端点夹在文件表格的「数据行视口」内
            // （列头下方、横向/纵向滚动条上方/左方），绝不盖住标题栏和别的控件。
            var viewport = GetFileListMarqueeBounds();
            var clampedX = Math.Clamp(position.X, viewport.Left, viewport.Right);
            var clampedY = Math.Clamp(position.Y, viewport.Top, viewport.Bottom);
            var left = Math.Min(_marqueeStart.X, clampedX);
            var top = Math.Min(_marqueeStart.Y, clampedY);
            var rect = new Rect(left, top, Math.Abs(clampedX - _marqueeStart.X), Math.Abs(clampedY - _marqueeStart.Y));
            if (_marqueeAdorner is not null)
            {
                _marqueeAdorner.Marquee = rect;
                _marqueeAdorner.InvalidateVisual();
            }

            var marqueeSelection = RowsIntersecting(rect);
            var next = new List<FileRow>();
            foreach (var row in _marqueeBaseSelection) if (!next.Contains(row)) next.Add(row);
            foreach (var row in marqueeSelection) if (!next.Contains(row)) next.Add(row);
            ApplyRowSelection(next);
            e.Handled = true;
            return;
        }

        if (_dragCandidate is null) return;
        if (Math.Abs(position.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragged = _dragRowsSnapshot.Where(Files.Contains).OrderBy(FileList.Items.IndexOf).ToList();
        if (dragged.Count == 0 || !dragged.Contains(_dragCandidate))
        {
            dragged = new List<FileRow> { _dragCandidate };
        }

        _dragRowsSnapshot = new List<FileRow>();
        _dragCandidate = null;
        var data = new DataObject(InternalDragFormat, dragged);
        DragDrop.DoDragDrop(FileList, data, DragDropEffects.Move);
    }

    /// <summary>文件数据行视口（FileList 坐标系）：扣掉列头高度与可见滚动条；无行时仍保留列头以下的空白区。</summary>
    private Rect GetFileListMarqueeBounds()
    {
        var bounds = new Rect(0, 0, Math.Max(0, FileList.ActualWidth), Math.Max(0, FileList.ActualHeight));
        void Visit(DependencyObject node)
        {
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is DataGridColumnHeader header && header.ActualHeight > 0)
                {
                    var bottom = header.TranslatePoint(new Point(0, header.ActualHeight), FileList).Y;
                    if (bottom > bounds.Top && bottom < bounds.Bottom)
                    {
                        bounds = new Rect(bounds.Left, bottom, bounds.Width, Math.Max(0, bounds.Bottom - bottom));
                    }
                }
                else if (child is ScrollBar bar && bar.IsVisible && bar.ActualHeight > 0)
                {
                    var origin = bar.TranslatePoint(new Point(0, 0), FileList);
                    if (bar.Orientation == Orientation.Horizontal && origin.Y > bounds.Top && origin.Y < bounds.Bottom)
                    {
                        bounds = new Rect(bounds.Left, bounds.Top, bounds.Width, Math.Max(0, origin.Y - bounds.Top));
                    }
                    else if (bar.Orientation == Orientation.Vertical && origin.X > bounds.Left && origin.X < bounds.Right)
                    {
                        bounds = new Rect(bounds.Left, bounds.Top, Math.Max(0, origin.X - bounds.Left), bounds.Height);
                    }
                }

                Visit(child);
            }
        }

        Visit(FileList);
        return new Rect(bounds.Left, bounds.Top, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height));
    }

    private static bool ExceededDragThreshold(Point position, Point start) =>
        Math.Abs(position.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(position.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    /// <summary>光标所在行号（表头以上夹到 0、列表下方夹到最后一行；空列表返回 -1）。</summary>
    private int RowIndexAtPoint(Point position)
    {
        if (Files.Count == 0) return -1;
        var hit = FileList.InputHitTest(position) as DependencyObject;
        if (FindGridRow(hit) is { Item: FileRow row })
        {
            var index = Files.IndexOf(row);
            if (index >= 0) return index;
        }

        // 没落在数据行上：根据可见行位置判断上方还是下方空白，夹到首/末行。
        if (FileList.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow first)
        {
            var firstTop = first.TranslatePoint(new Point(0, 0), FileList).Y;
            if (position.Y < firstTop) return 0;
        }

        if (FileList.ItemContainerGenerator.ContainerFromIndex(Files.Count - 1) is DataGridRow last)
        {
            var lastBottom = last.TranslatePoint(new Point(0, last.ActualHeight), FileList).Y;
            if (position.Y > lastBottom) return Files.Count - 1;
        }

        return Files.Count - 1;
    }

    private List<FileRow> RowsIntersecting(Rect marquee)
    {
        var result = new List<FileRow>();
        for (var i = 0; i < Files.Count; i++)
        {
            if (FileList.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow container) continue;
            var origin = container.TranslatePoint(new Point(0, 0), FileList);
            var bounds = new Rect(origin.X, origin.Y, Math.Max(1, container.ActualWidth), Math.Max(1, container.ActualHeight));
            if (bounds.IntersectsWith(marquee)) result.Add(Files[i]);
        }

        return result;
    }

    private void ApplyRowSelection(IReadOnlyList<FileRow> rows)
    {
        FileList.UnselectAll();
        foreach (var row in rows)
        {
            if (Files.Contains(row)) FileList.SelectedItems.Add(row);
        }
    }

    private void ResetSelectionGesture(bool removeMarquee)
    {
        _dragCandidate = null;
        _dragRowsSnapshot = new List<FileRow>();
        _selectionAnchorIndex = -1;
        _selectionDragActive = false;
        _marqueeCandidate = false;
        _marqueeActive = false;
        _marqueeBaseSelection = new List<FileRow>();
        if (removeMarquee && _marqueeAdorner is not null && _marqueeLayer is not null)
        {
            _marqueeLayer.Remove(_marqueeAdorner);
        }

        _marqueeAdorner = null;
        _marqueeLayer = null;
        if (_selectionDragCaptured)
        {
            _selectionDragCaptured = false;
            if (FileList.IsMouseCaptured) FileList.ReleaseMouseCapture();
        }
    }

    private void OnFileListMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_selectionDragActive || _marqueeActive)
        {
            ResetSelectionGesture(removeMarquee: true);
            e.Handled = true;
            return;
        }

        ResetSelectionGesture(removeMarquee: true);
    }

    private void ApplyInternalRowDrop(IReadOnlyList<FileRow> dragged, DragEventArgs e)
    {
        var row = FindGridRow(e.OriginalSource as DependencyObject);
        var targetRow = row?.Item as FileRow;
        if (targetRow is not null && dragged.Contains(targetRow))
        {
            return;
        }

        var originalIndices = dragged.Select(r => Files.IndexOf(r)).Where(i => i >= 0).ToList();
        if (originalIndices.Count == 0) return;
        var insertAt = targetRow is null ? Files.Count : Files.IndexOf(targetRow);
        if (targetRow is not null && row is not null && e.GetPosition(row).Y > row.ActualHeight / 2)
        {
            insertAt++;
        }

        var adjusted = insertAt - originalIndices.Count(i => i < insertAt);
        adjusted = Math.Clamp(adjusted, 0, Files.Count - originalIndices.Count);
        var ordered = dragged.Where(r => Files.Contains(r)).OrderBy(FileList.Items.IndexOf).ToList();
        foreach (var item in ordered) Files.Remove(item);
        for (var i = 0; i < ordered.Count; i++)
        {
            Files.Insert(Math.Min(adjusted + i, Files.Count), ordered[i]);
        }

        SelectFileRange(adjusted, adjusted + ordered.Count - 1);
        ClearPreview("排序已变化：请重新预演。");
        StatusBlock.Text = $"已拖拽排序：移动 {ordered.Count} 个文件到第 {adjusted + 1} 位。";
        PushLog($"↕ 拖拽排序：{ordered.Count} 个文件 → 第 {adjusted + 1} 位。");
    }

    private void OnFileListMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 只有落在数据行上才视为打开文件（避免双击表头/空白区域误触）。
        var row = FindGridRow(e.OriginalSource as DependencyObject);
        if (row?.Item is not FileRow file) return;
        OpenFileExternally(file);
        e.Handled = true;
    }

    private void OpenFileExternally(FileRow row)
    {
        if (TryOpenRowFile(row, out var path))
        {
            StatusBlock.Text = $"已用系统默认程序打开：{row.Label}";
            PushLog($"打开/预览原文件：{row.Label}");
        }
        else
        {
            StatusBlock.Text = $"无法用系统默认程序打开：{row.Label}（仅支持文档/图片类文件，可执行文件/脚本已拒绝）";
        }
    }

    /// <summary>原件优先；原件不存在时回退暂存副本。只读操作，不看冻结状态。</summary>
    private static bool TryOpenRowFile(FileRow row, out string path)
    {
        path = File.Exists(row.Path) ? row.Path : row.StagedPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        return Hn.Desktop.Preferences.ControlledProcessLauncher.TryOpenDocument(path);
    }

    /// <summary>回车打开表格选中的全部文件：与双击同一口径（原件优先），多选逐个打开并汇总日志。</summary>
    internal void OpenSelectedFilesDefault()
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var opened = 0;
        var failed = new List<string>();
        foreach (var row in rows)
        {
            if (TryOpenRowFile(row, out _)) opened++;
            else failed.Add(row.Label);
        }

        if (opened > 0)
        {
            StatusBlock.Text = $"已用系统默认程序打开 {opened} 个文件。";
        }

        if (opened > 1) PushLog($"已用默认程序打开 {opened} 个文件");
        if (failed.Count > 0)
        {
            var summary = string.Join("、", failed.Take(5)) + (failed.Count > 5 ? "…" : "");
            StatusBlock.Text = $"有文件没能打开（{summary}）；请检查原文件是否存在或系统关联。";
            PushLog("有文件没能打开（找不到原文件，或系统没有关联的打开方式）：" + summary);
        }
    }

    /// <summary>
    /// Ctrl+= / Ctrl+-：对表格选中的每个文件各自 ±1 份（不是把面板值套给整片选区）；
    /// 夹在 1–99（对齐 Python COPIES_MIN/MAX 与 _on_shortcut_copies）；冻结页拒绝修改。
    /// </summary>
    internal void AdjustSelectedCopiesFromShortcut(int delta)
    {
        var rows = SelectedRows();
        if (rows.Count == 0)
        {
            PushLog("没选中文件：Ctrl+= / Ctrl+- 改的是选中文件的份数");
            StatusBlock.Text = "没选中文件：请先在文件表格里选中要改份数的行。";
            return;
        }
        if (_activeTab.IsFrozen)
        {
            PushLog("当前标签页已锁定，份数不能改（要改请右键「添加到新标签页」）");
            StatusBlock.Text = "当前标签页已锁定，份数不能改。";
            return;
        }

        var step = delta >= 0 ? 1 : -1;
        var limit = step > 0 ? FileRow.MaxCopies : FileRow.MinCopies;
        var changed = 0;
        var atLimit = 0;
        foreach (var row in rows)
        {
            var old = Math.Clamp(row.Copies ?? FileRow.MinCopies, FileRow.MinCopies, FileRow.MaxCopies);
            var next = Math.Clamp(old + step, FileRow.MinCopies, FileRow.MaxCopies);
            if (next == old)
            {
                atLimit++;
                continue;
            }
            row.CopiesText = next.ToString(System.Globalization.CultureInfo.InvariantCulture);
            changed++;
        }

        if (changed == 0)
        {
            if (atLimit > 0)
            {
                PushLog($"选中的 {atLimit} 个文件都已经是 {limit} 份了，不能再{(step > 0 ? "加" : "减")}");
                StatusBlock.Text = $"选中的文件都已经是 {limit} 份了。";
            }
            return;
        }

        RefreshTotals();
        // 份数变化会改变「多份对照」可用性（仅份数 > 1 且物理页数 > 1 可启用）。
        UpdateRowDependentControls();
        SaveWorkspaceState();
        var message = $"份数{(step > 0 ? "加" : "减")} 1：{changed} 个文件"
            + (atLimit > 0 ? $"（另 {atLimit} 个已在 {limit} 份边界）" : "");
        StatusBlock.Text = message + "。";
        PushLog(message);
    }
}
