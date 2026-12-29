using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private void OnClearPendingFilter(object? sender, RoutedEventArgs e)
    {
        FilterInput.Clear();
        if (FilterInput.Text != appliedFilter) RebuildTree(retain: false);
        P4ListMenu.FocusSelection(PendingTree);
    }

    private void OnPendingFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            OnClearPendingFilter(sender, e);
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || !PendingTree.IsEffectivelyVisible) return;
            if (PendingTree.SelectedIndex < 0 && visibleRows.Count > 0)
                PendingTree.SelectedItem = visibleRows.FirstOrDefault(n => n.IsFile && !n.InShelf)
                    ?? visibleRows.FirstOrDefault(n => n.IsFile) ?? visibleRows[0];
            P4ListMenu.FocusSelection(PendingTree);
        }, DispatcherPriority.Loaded);
    }

    private async Task RenamePendingAsync(PendingFileItem file)
    {
        Peek.Close(animate: false);
        var result = await LocalFiles.RenameAsync(null, file);
        if (!disposed && result != null) SummaryText.Text = result;
    }

    private void BuildPendingMenu(P4ListMenu menu)
    {
        if (page != Page.Pending || GetEditWorkspaceForCreate() is not { } ws || currentSnapshot is not { } snapshot)
            return;
        var nodes = SelectedNodes;
        var node = nodes.Count == 1 ? nodes[0] : null;
        if (node?.IsMore == true)
        {
            menu.Add("显示更多", () => ToggleRow(node));
            return;
        }

        var opened = SelectedPendingFiles();
        var shelf = SelectedShelf(nodes);
        var owned = node?.Changelist is { } change && node.IsChangelist &&
            (change.IsDefault || P4ChangelistSource.OwnsChange(ws, change));
        if (node?.File is { } file) AddFileActions(menu, ws, node, file);
        else if (node?.IsDirectory == true)
            menu.Add("目录历史", () => _ = UsePendingFolderAsync(ws, node, PendingFolderAction.History), Key.T);
        if (node is { IsChangelist: true, Changelist: { } cl } && opened.Length > 0 &&
            opened.Length == cl.Files.Count)
            menu.Add("打开整单对比", () => TryOpenDiffForNode(node), Key.D);
        else if (node?.File == null && nodes.Count > 0 && nodes.All(n => !n.IsMore) &&
            (opened.Length > 0 || nodes.Any(n => n.InShelf)))
            menu.Add("查看所选差异摘要", () => _ = ShowPendingSummaryAsync(nodes), Key.D);
        if (node?.IsChangelist == true && shelf != null)
            menu.Add("查看搁置文件", () => _ = ShowPendingShelfAsync(node), opened.Length == 0 ? Key.D : Key.None);

        if (opened.Length > 0)
        {
            menu.Group();
            menu.Add($"核对并提交 {opened.Length} 个文件…", () => OnPendingSubmit(null, new()), Key.S,
                enabled: PendingSubmit.IsEnabled);
            if (opened.Any(f => f.Action is "edit" or "integrate"))
                menu.Add(opened.Length == 1 ? "拉新 / 解决冲突…" : "拉新所选文件…",
                    () => _ = ResolvePendingAsync(opened), Key.G, P4ListMenu.CtrlShift);
            if (opened.Any(f => f.Unresolved) && opened.Length > 1)
                menu.Add("逐个解决冲突…", () => _ = ResolvePendingAsync(opened, conflictsOnly: true));
            menu.Add("仅还原未修改的文件…", () => _ = RevertPendingAsync(true),
                enabled: opened.Any(f => f.Action == "edit"));
            menu.Add($"还原所选 {opened.Length} 个文件…", () => _ = RevertPendingAsync(false), Key.R);
            menu.Group();
            menu.Add("移动到其他待提交单…", () => _ = MoveSelectedFilesAsync(opened), Key.M);
            if (opened.Any(f => f.ChangeNumber > 0))
                menu.Add("移回 default", () => _ = MoveSelectedFilesAsync(opened, 0));
            menu.Add("移动到新待提交单…", () => _ = CreateChangelistAsync(opened), Key.N);
            menu.Add("搁置所选文件…", () => _ = ShelvePendingAsync(), Key.H, enabled: CanShelvePending(nodes));
        }

        if (shelf != null)
        {
            menu.Add("取回搁置文件…", () => _ = UnshelvePendingAsync(), Key.H, P4ListMenu.CtrlShift);
            // Delete belongs to a shelf row. On its CL it must never silently mean "delete shelf".
            menu.Add("移除搁置文件…", () => _ = ReviewShelfAsync(shelf, nodes, true),
                node?.IsChangelist == true ? Key.None : Key.Delete, KeyModifiers.None);
        }
        if ((nodes.Count == 0 || owned) && !string.IsNullOrWhiteSpace(ws.Stream))
            menu.Add("按单号取回搁置…", () => _ = TakeSharedShelfAsync(node?.ChangeNumber));

        if (opened.Length > 0)
        {
            menu.Group();
            if (opened.All(f => f.OurLock == false && f.OtherLock.Length == 0))
                menu.Add("锁定提交", () => _ = ChangeLockAsync(opened, true), Key.L);
            if (opened.All(f => f.OurLock == true))
                menu.Add("释放提交锁", () => _ = ChangeLockAsync(opened, false), Key.U);
        }
        if (nodes.Count == 0 || node?.IsChangelist == true)
        {
            menu.Group();
            menu.Add("新建空 CL…", () => _ = CreateChangelistAsync([]), Key.N,
                nodes.Count == 0 || node?.Changelist is { HasShelf: false, Files.Count: 0 }
                    ? KeyModifiers.Control : P4ListMenu.CtrlShift);
        }
        if (node is { IsChangelist: true, Changelist: { IsDefault: false } edit } && owned)
        {
            menu.Add("修改待提交说明…", () => _ = EditDescriptionAsync(node, ws), Key.E);
            if (edit.Files.Count == 0 && !edit.HasShelf && snapshot.ShelfWarning == null)
                menu.Add("删除空 CL…", () => _ = DeleteEmptyAsync(ws, edit), Key.Delete, KeyModifiers.None);
        }

        menu.Group();
        if (node?.File is { } local) AddFileLocations(menu, local.DepotPath, ws, includePending: local.IsShelved);
        else if (node?.IsDirectory == true)
            menu.Add("在资源管理器中显示", () => _ = UsePendingFolderAsync(ws, node, PendingFolderAction.Explorer),
                Key.S, P4ListMenu.CtrlShift);
        if (nodes.Count > 0 && nodes.All(n => !n.IsMore))
            menu.Submenu("复制", copy => AddPendingCopyActions(copy, ws, nodes));

        if (node is { CanExpand: true } && node is not { IsShelf: true, Changelist.ShelfFiles: null })
        {
            void Expand(bool expanded)
            {
                node.SetExpandedRecursive(expanded);
                RefreshVisibleRows(node, keepViewport: true);
            }
            menu.Group();
            menu.Add("展开全部子项", () => Expand(true));
            menu.Add("折叠全部子项", () => Expand(false));
        }
        if (nodes.Count == 0)
        {
            menu.Add("展开全部", () => SetAllExpanded(true));
            menu.Add("折叠全部", () => SetAllExpanded(false));
            if (!string.IsNullOrEmpty(FilterInput.Text)) menu.Add("清除筛选", () => OnClearPendingFilter(null, new()));
        }
        menu.Add("刷新待提交", () => _ = RefreshPendingAsync(), Key.F5, KeyModifiers.None);
    }

    private void AddFileActions(P4ListMenu menu, P4WorkspaceRecord ws, PendingTreeNode node, PendingFileItem file)
    {
        var canPreview = P4ChangelistSource.CanPreview(file) && (file.IsAdded || file.HaveRevision > 0) &&
            (!file.IsShelved || file.ChangeNumber > 0);
        menu.Add(file.IsShelved ? "对比搁置文件" : "对比本地与已同步版",
            () => _ = OpenPeekAsync(ws, file), Key.D, enabled: canPreview);
        if (file.IsShelved && !file.IsRemoved)
            menu.Add("搁置版与本地对比", () => _ = OpenPeekAsync(ws, file, shelfLocal: true),
                Key.D, P4ListMenu.CtrlShift, canPreview);
        if (!file.IsShelved)
        {
            var origin = currentSnapshot?.Changelists.FirstOrDefault(c => c.Number == node.ChangeNumber);
            if (!file.IsRemoved && origin?.HasShelf == true && onlySubmittedPaths == null &&
                origin.ShelfFiles?.Any(f => !f.IsRemoved && f.DepotPath == file.DepotPath) != false)
                menu.Add("搁置版与本地对比", () => _ = CompareWithShelfAsync(ws, file), enabled: canPreview);
            menu.Add("打开整单对比", () => TryOpenDiffForNode(node));
            if (file.Action == "edit")
                menu.Add("重命名 / 移动…", () => _ = RenamePendingAsync(file), Key.F2, KeyModifiers.None,
                    !file.Behind && !file.Unresolved && file.OtherLock.Length == 0);
        }
        menu.Add("文件历史 / 取旧版", () => ShowFileHistory(ws, file.DepotPath), Key.T, enabled: !file.IsAdded);
        if (!file.IsAdded)
        {
            var image = P4ChangelistSource.HasPictureHistory(file.DepotPath);
            if (image)
                menu.Add("按图找版本…", () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Pictures));
            menu.Submenu("更多历史与对比", history =>
            {
                history.Add(P4ListMenu.TimelineLabel(file.DepotPath), () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Timeline),
                    Key.T, P4ListMenu.CtrlShift, canPreview && (image || P4ChangelistSource.CreatePreviewAsset(file, ws.Root, ws.ToConnection()).IsText));
                history.Add("查改名前的文件", () => ShowFileHistory(ws, file.DepotPath, HistoryStart.PreviousName),
                    Key.R, P4ListMenu.CtrlShift);
                if (!file.IsShelved)
                    history.Add("选择版本对比…", () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Compare),
                        Key.D, P4ListMenu.CtrlShift, canPreview);
            });
        }
        menu.Add("查看签出人和锁…", () => _ = P4CheckoutDialog.ShowAsync(this, ws.Root, ws.ToConnection(), file.DepotPath));
    }

    private void AddPendingCopyActions(P4ListMenu menu, P4WorkspaceRecord ws, IReadOnlyList<PendingTreeNode> nodes)
    {
        void Copy(IEnumerable<string> lines) =>
            _ = P4ListMenu.CopyAsync(this, string.Join(Environment.NewLine, lines), message => SummaryText.Text = message);
        if (nodes.All(n => n.IsFile))
        {
            menu.Add("复制文件名", () => Copy(nodes.Select(n => n.File!.FileName)), Key.C);
            menu.Add("复制 Depot 路径", () => Copy(nodes.Select(n => n.File!.DepotPath)), Key.C, P4ListMenu.CtrlShift);
            menu.Add("复制本地路径", () => _ = CopyPendingPathsAsync(ws, nodes), Key.C, KeyModifiers.Control | KeyModifiers.Alt);
        }
        else if (nodes.All(n => n.IsDirectory))
        {
            menu.Add("复制目录路径", () => Copy(nodes.Select(n => "//" + n.FullPath.Trim('/'))), Key.C, P4ListMenu.CtrlShift);
            if (nodes is [var folder])
                menu.Add("复制本地目录路径", () => _ = UsePendingFolderAsync(ws, folder, PendingFolderAction.Copy),
                    Key.C, KeyModifiers.Control | KeyModifiers.Alt);
        }

        var ids = nodes.Select(n => n.ChangeNumber).Distinct().ToArray();
        menu.Add("复制 CL 编号", () => Copy([string.Join(", ", ids.Select(n => n == 0 ? "default" : n.ToString()))]),
            nodes.All(n => n.IsChangelist || n.IsShelf) ? Key.C : Key.None);
        if (nodes.All(n => n.ChangeNumber > 0) && currentSnapshot is { } snapshot)
            menu.Add("复制提交说明", () => Copy(ids.Select(n => snapshot.Changelists.First(c => c.Number == n).Description)));
    }

    private async Task ChangeLockAsync(PendingFileItem[] files, bool take)
    {
        var ws = SelectedWorkspace;
        var result = await LocalFiles.ChangeLockAsync(take, files);
        if (!disposed && ws == SelectedWorkspace && result != null) SummaryText.Text = result;
    }

    private async Task DeleteEmptyAsync(P4WorkspaceRecord ws, PendingChangelistItem change)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var cancel = P4FileReview.Button("取消");
        var remove = P4FileReview.Button("删除空 CL", true);
        var actions = P4FileReview.Line(cancel, remove);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 16 };
        content.Children.Add(P4FileReview.Note($"删除空的待提交单 CL {change.Number}？删除后将无法恢复说明。"));
        content.Children.Add(new ScrollViewer { MaxHeight = 100, Content = P4FileReview.Note(change.Description) });
        content.Children.Add(actions);
        var dialog = P4FileReview.Dialog("删除空 CL", content, 500, 245);
        remove.Click += (_, _) => dialog.Close(true);
        try
        {
            if (await P4FileReview.ShowAsync<bool>(owner, dialog, cancel, lifetime.Token) != true ||
                GetEditWorkspaceForCreate() != ws) return;
            await P4ChangelistSource.DeleteEmptyChangeAsync(ws, change, lifetime.Token);
            await RefreshAfterEditAsync(ws);
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = $"已删除空 CL {change.Number}。";
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }
}
