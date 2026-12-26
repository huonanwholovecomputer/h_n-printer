using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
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

            StatusBlock.Text = $"{(reverse ? "已撤销添加" : "已重做删除")}：移除 {entry.Rows.Count} 个文件。";
        }
        else
        {
            var index = Math.Clamp(entry.Index, 0, entry.Tab.Files.Count);
            foreach (var row in entry.Rows)
            {
                entry.Tab.Files.Insert(Math.Min(index, entry.Tab.Files.Count), row);
                index++;
            }

            StatusBlock.Text = $"{(reverse ? "已恢复" : "已重做添加")} {entry.Rows.Count} 个文件。";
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
        StatusBlock.Text = $"已{(direction < 0 ? "上移" : "下移")} {indices.Count} 个文件。";
        return true;
    }

    private void MoveSelectedBlockTo(bool top)
    {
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

    private void CopyPriceDetailToClipboard()
    {
        var blocked = PriceCopyBlockMessage("复制计费明细", _activeTab.Files);
        if (blocked.Length > 0)
        {
            StatusBlock.Text = blocked;
            PushLog("⚠ 复制计费明细被拦截：" + blocked);
            return;
        }

        RefreshTotals();
        try
        {
            Clipboard.SetText(_priceDetailSnapshot ?? "");
            StatusBlock.Text = "已复制计费明细。";
            PushLog("✅ 已复制计费明细。");
        }
        catch (Exception exception) when (exception is COMException or ExternalException or InvalidOperationException)
        {
            StatusBlock.Text = "复制失败（剪贴板被占用）：" + exception.Message;
        }
    }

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

        if (textEditing)
        {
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

    private void OnFileListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var indices = SelectedIndices();
        var has = indices.Count > 0;
        var first = has ? indices[0] : -1;
        var last = has ? indices[^1] : -1;
        var selectedRows = has ? SelectedRows() : new List<FileRow>();
        CtxMoveUp.IsEnabled = has && first > 0;
        CtxMoveDown.IsEnabled = has && last < Files.Count - 1;
        CtxMoveTop.IsEnabled = CtxMoveUp.IsEnabled;
        CtxMoveBottom.IsEnabled = CtxMoveDown.IsEnabled;
        CtxBundle.IsEnabled = has;
        CtxUnbundle.IsEnabled = selectedRows.Any(r => r.BundleId.Length > 0);
        CtxRemove.IsEnabled = has;
        CtxAddToNewTab.IsEnabled = has && _activeTab.IsFrozen;
        CtxReconvert.IsEnabled = has;
        CtxToggleBlankTail.IsEnabled = has;
        CtxToggleBlankTail.Header = has && selectedRows[0].BlankTailExclude ? "恢复末尾空白页" : "排除末尾空白页";
    }

    private void OnCtxMoveUpClick(object sender, RoutedEventArgs e) => MoveSelectedBlock(-1);

    private void OnCtxMoveDownClick(object sender, RoutedEventArgs e) => MoveSelectedBlock(1);

    private void OnCtxMoveTopClick(object sender, RoutedEventArgs e) => MoveSelectedBlockTo(top: true);

    private void OnCtxMoveBottomClick(object sender, RoutedEventArgs e) => MoveSelectedBlockTo(top: false);

    private void OnCtxRemoveClick(object sender, RoutedEventArgs e) => RemoveSelectedFiles();

    private void OnCtxBundleClick(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var id = $"GRP-{DateTime.Now:HHmmss}-{++_bundleSequence:00}";
        foreach (var row in rows) row.BundleId = id;
        StatusBlock.Text = $"已将 {rows.Count} 个文件捆绑成集合 {id}。";
        PushLog($"🧷 捆绑集合 {id}：{rows.Count} 个文件。");
    }

    private void OnCtxUnbundleClick(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        foreach (var row in rows) row.BundleId = "";
        if (rows.Count > 0)
        {
            StatusBlock.Text = $"已解除 {rows.Count} 个文件的集合捆绑。";
            PushLog($"🔗 解绑集合：{rows.Count} 个文件。");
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
        PushLog($"➕ 从冻结页复制 {sources.Count} 个文件到新标签页 {tab.DisplayTitle}。");
    }

    private FileRow CloneRowForTab(FileRow source)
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
            AgentRemark = source.AgentRemark,
            CopiesText = source.CopiesText,
            PageRange = source.PageRange,
        FirstPageSimplex = source.FirstPageSimplex,
            SimplexPages = source.SimplexPages,
            BlankTailExclude = source.BlankTailExclude,
        };
        if (source.PageCount is int pages && pages > 0) copy.ApplyInspect(pages, source.LandscapePages);
        if (_rowCloudTasks.TryGetValue(source, out var task)) _rowCloudTasks[copy] = task;
        if (_convertedPreview.TryGetValue(source, out var pdf)) _convertedPreview[copy] = pdf;
        return copy;
    }

    private void OnCtxToggleBlankTailClick(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var next = !rows[0].BlankTailExclude;
        foreach (var row in rows) row.BlankTailExclude = next;
        StatusBlock.Text = next ? $"已对 {rows.Count} 个文件排除末尾空白页。" : $"已恢复 {rows.Count} 个文件的末尾空白页。";
        RefreshTotals();
    }

    private async void OnCtxReconvertClick(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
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

            var converted = await ConvertToPdfAsync(row, null, convertedCount + 1, CancellationToken.None).ConfigureAwait(true);
            if (converted is null) continue;
            convertedCount++;
            _convertedPreview[row] = converted;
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
        PushLog($"🔄 重新转换/检测：{rows.Count} 个文件。");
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

    private static DataGridRow? FindGridRow(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is DataGridRow row) return row;
        }

        return null;
    }

    private void OnFileListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindGridRow(e.OriginalSource as DependencyObject) is { Item: FileRow row })
        {
            _dragCandidate = row;
            _dragStartPoint = e.GetPosition(FileList);
        }
        else
        {
            _dragCandidate = null;
        }
    }

    private void OnFileListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate is null || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(FileList);
        if (Math.Abs(position.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragged = SelectedRows();
        if (!dragged.Contains(_dragCandidate)) dragged = new List<FileRow> { _dragCandidate };
        dragged = dragged.OrderBy(FileList.Items.IndexOf).ToList();
        _dragCandidate = null;
        var data = new DataObject(InternalDragFormat, dragged);
        DragDrop.DoDragDrop(FileList, data, DragDropEffects.Move);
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
        var path = File.Exists(row.Path) ? row.Path : row.StagedPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusBlock.Text = $"原文件不存在：{row.Label}";
            return;
        }

        if (Hn.Desktop.Preferences.ControlledProcessLauncher.TryOpenDocument(path))
        {
            StatusBlock.Text = $"已用系统默认程序打开：{row.Label}";
            PushLog($"👁 打开/预览原文件：{row.Label}");
        }
        else
        {
            StatusBlock.Text = $"无法用系统默认程序打开：{row.Label}（仅支持文档/图片类文件，可执行文件/脚本已拒绝）";
        }
    }
}
