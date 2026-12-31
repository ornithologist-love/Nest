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
        ClosePreview();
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
            menu.Add(Tr("pending.showMore"), () => ToggleRow(node));
            return;
        }

        var opened = SelectedPendingFiles();
        var shelf = SelectedShelf(nodes);
        var owned = node?.Changelist is { } change && node.IsChangelist &&
            (change.IsDefault || P4ChangelistSource.OwnsChange(ws, change));
        if (node?.File is { } file) AddFileActions(menu, ws, node, file);
        else if (node?.IsDirectory == true)
            menu.Add(Tr("common.folderHistory"), () => _ = UsePendingFolderAsync(ws, node, PendingFolderAction.History), Key.T);
        if (node != null)
            menu.Add(Tr("pending.viewWholeInMine"), () => OpenReview(node), Key.D);
        if (node?.File == null && nodes.Count > 0 && nodes.All(n => !n.IsMore) &&
            (opened.Length > 0 || nodes.Any(n => n.InShelf)))
            menu.Add(Tr("pending.viewSelectedDiffSummary"), () => _ = ShowPendingSummaryAsync(nodes));
        if (node?.IsChangelist == true && shelf != null)
            menu.Add(Tr("pending.viewShelfFiles"), () => _ = ShowPendingShelfAsync(node));

        if (opened.Length > 0)
        {
            menu.Group();
            if (SelectedSubmitCl(nodes) is { } submitCl)
                menu.Add(Tr("pending.submitTitle", submitCl.IsDefault ? "default" : $"CL {submitCl.DisplayNumber}"),
                    () => OnPendingSubmit(null, new()), Key.S,
                    enabled: PendingSubmit.IsEnabled);
            if (opened.Any(f => f.Action is "edit" or "integrate"))
                menu.Add(opened.Length == 1 ? Tr("pending.syncOrResolve") : Tr("common.syncSelected"),
                    () => _ = ResolvePendingAsync(opened), Key.G, P4ListMenu.CtrlShift);
            if (opened.Any(f => f.Unresolved) && opened.Length > 1)
                menu.Add(Tr("pending.resolveOneByOne"), () => _ = ResolvePendingAsync(opened, conflictsOnly: true));
            menu.Add(Tr("common.revertUnchanged"), () => _ = RevertPendingAsync(true),
                enabled: opened.Any(f => f.Action == "edit"));
            menu.Add(Tr("pending.revertSelectedCount", opened.Length), () => _ = RevertPendingAsync(false), Key.R);
            menu.Group();
            menu.Add(Tr("pending.moveToOtherPending"), () => _ = MoveSelectedFilesAsync(opened), Key.M);
            if (opened.Any(f => f.ChangeNumber > 0))
                menu.Add(Tr("pending.moveBackDefault"), () => _ = MoveSelectedFilesAsync(opened, 0));
            menu.Add(Tr("pending.moveToNewPending"), () => _ = CreateChangelistAsync(opened), Key.N);
            menu.Add(Tr("pending.shelveSelected"), () => _ = ShelvePendingAsync(), Key.H, enabled: CanShelvePending(nodes));
        }

        if (shelf != null)
        {
            menu.Add(Tr("pending.unshelveFiles"), () => _ = UnshelvePendingAsync(), Key.H, P4ListMenu.CtrlShift);
            // Delete belongs to a shelf row. On its CL it must never silently mean "delete shelf".
            menu.Add(Tr("pending.removeShelfFiles"), () => _ = ReviewShelfAsync(shelf, nodes, true),
                node?.IsChangelist == true ? Key.None : Key.Delete, KeyModifiers.None);
        }
        if ((nodes.Count == 0 || owned) && !string.IsNullOrWhiteSpace(ws.Stream))
            menu.Add(Tr("common.unshelveByNumber"), () => _ = TakeSharedShelfAsync(node?.ChangeNumber));

        if (opened.Length > 0)
        {
            menu.Group();
            if (opened.All(f => f.OurLock == false && f.OtherLock.Length == 0))
                menu.Add(Tr("common.lock"), () => _ = ChangeLockAsync(opened, true), Key.L);
            if (opened.All(f => f.OurLock == true))
                menu.Add(Tr("common.unlock"), () => _ = ChangeLockAsync(opened, false), Key.U);
        }
        if (nodes.Count == 0 || node?.IsChangelist == true)
        {
            menu.Group();
            menu.Add(Tr("pending.newEmptyCl"), () => _ = CreateChangelistAsync([]), Key.N,
                nodes.Count == 0 || node?.Changelist is { HasShelf: false, Files.Count: 0 }
                    ? KeyModifiers.Control : P4ListMenu.CtrlShift);
        }
        if (node is { IsChangelist: true, Changelist: { IsDefault: false } edit } && owned)
        {
            menu.Add(Tr("pending.editPendingDescription"), () => _ = EditDescriptionAsync(node, ws), Key.E);
            if (edit.Files.Count == 0 && !edit.HasShelf && snapshot.ShelfWarning == null)
                menu.Add(Tr("pending.deleteEmptyClEllipsis"), () => _ = DeleteEmptyAsync(ws, edit), Key.Delete, KeyModifiers.None);
        }

        menu.Group();
        if (node?.File is { } local) AddFileLocations(menu, local.DepotPath, ws, includePending: local.IsShelved);
        else if (node?.IsDirectory == true)
            menu.Add(Tr("common.showInExplorer"), () => _ = UsePendingFolderAsync(ws, node, PendingFolderAction.Explorer),
                Key.S, P4ListMenu.CtrlShift);
        if (nodes.Count > 0 && nodes.All(n => !n.IsMore))
            menu.Submenu(Tr("common.copy"), copy => AddPendingCopyActions(copy, ws, nodes));

        if (node is { CanExpand: true } && node is not { IsShelf: true, Changelist.ShelfFiles: null })
        {
            void Expand(bool expanded)
            {
                node.SetExpandedRecursive(expanded);
                RefreshVisibleRows(node, keepViewport: true);
            }
            menu.Group();
            menu.Add(Tr("pending.expandChildren"), () => Expand(true));
            menu.Add(Tr("pending.collapseChildren"), () => Expand(false));
        }
        if (nodes.Count == 0)
        {
            menu.Add(Tr("pending.expandAll"), () => SetAllExpanded(true));
            menu.Add(Tr("pending.collapseAll"), () => SetAllExpanded(false));
            if (!string.IsNullOrEmpty(FilterInput.Text)) menu.Add(Tr("common.clearFilter"), () => OnClearPendingFilter(null, new()));
        }
        menu.Add(Tr("pending.refreshPending"), () => _ = RefreshPendingAsync(), Key.F5, KeyModifiers.None);
    }

    private void AddFileActions(P4ListMenu menu, P4WorkspaceRecord ws, PendingTreeNode node, PendingFileItem file)
    {
        var canPreview = P4ChangelistSource.CanPreview(file) && (file.IsAdded || file.HaveRevision > 0) &&
            (!file.IsShelved || file.ChangeNumber > 0);
        menu.Add(file.IsShelved ? Tr("pending.diffShelfFile") : Tr("common.diffLocalHave"),
            () => _ = OpenPeekAsync(ws, file), enabled: canPreview);
        if (file.IsShelved && !file.IsRemoved)
            menu.Add(Tr("pending.diffShelfLocal"), () => _ = OpenPeekAsync(ws, file, shelfLocal: true),
                Key.D, P4ListMenu.CtrlShift, canPreview);
        if (!file.IsShelved)
        {
            var origin = currentSnapshot?.Changelists.FirstOrDefault(c => c.Number == node.ChangeNumber);
            if (!file.IsRemoved && origin?.HasShelf == true && onlySubmittedPaths == null &&
                origin.ShelfFiles?.Any(f => !f.IsRemoved && f.DepotPath == file.DepotPath) != false)
                menu.Add(Tr("pending.diffShelfLocal"), () => _ = CompareWithShelfAsync(ws, file), enabled: canPreview);
            if (file.Action == "edit")
                menu.Add(Tr("common.renameMove"), () => _ = RenamePendingAsync(file), Key.F2, KeyModifiers.None,
                    !file.Behind && !file.Unresolved && file.OtherLock.Length == 0);
        }
        menu.Add(Tr("pending.fileHistoryGetOld"), () => ShowFileHistory(ws, file.DepotPath), Key.T, enabled: !file.IsAdded);
        if (!file.IsAdded)
        {
            var image = P4ChangelistSource.HasPictureHistory(file.DepotPath);
            if (image)
                menu.Add(Tr("common.findByImage"), () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Pictures));
            menu.Submenu(Tr("common.moreHistory"), history =>
            {
                history.Add(P4ListMenu.TimelineLabel(file.DepotPath), () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Timeline),
                    Key.T, P4ListMenu.CtrlShift, canPreview && (image || P4ChangelistSource.CreatePreviewAsset(file, ws.Root, ws.ToConnection()).IsText));
                history.Add(Tr("common.findBeforeRename"), () => ShowFileHistory(ws, file.DepotPath, HistoryStart.PreviousName),
                    Key.R, P4ListMenu.CtrlShift);
                if (!file.IsShelved)
                    history.Add(Tr("common.chooseRevision"), () => ShowFileHistory(ws, file.DepotPath, HistoryStart.Compare),
                        Key.D, P4ListMenu.CtrlShift, canPreview);
            });
        }
        menu.Add(Tr("common.viewLocks"), () => _ = P4CheckoutDialog.ShowAsync(this, ws.Root, ws.ToConnection(), file.DepotPath));
    }

    private void AddPendingCopyActions(P4ListMenu menu, P4WorkspaceRecord ws, IReadOnlyList<PendingTreeNode> nodes)
    {
        void Copy(IEnumerable<string> lines) =>
            _ = P4ListMenu.CopyAsync(this, string.Join(Environment.NewLine, lines), message => SummaryText.Text = message);
        if (nodes.All(n => n.IsFile))
        {
            menu.Add(Tr("common.copyFileName"), () => Copy(nodes.Select(n => n.File!.FileName)), Key.C);
            menu.Add(Tr("common.copyDepotPath"), () => Copy(nodes.Select(n => n.File!.DepotPath)), Key.C, P4ListMenu.CtrlShift);
            menu.Add(Tr("common.copyLocalPath"), () => _ = CopyPendingPathsAsync(ws, nodes), Key.C, KeyModifiers.Control | KeyModifiers.Alt);
        }
        else if (nodes.All(n => n.IsDirectory))
        {
            menu.Add(Tr("pending.copyFolderPath"), () => Copy(nodes.Select(n => "//" + n.FullPath.Trim('/'))), Key.C, P4ListMenu.CtrlShift);
            if (nodes is [var folder])
                menu.Add(Tr("pending.copyLocalFolderPath"), () => _ = UsePendingFolderAsync(ws, folder, PendingFolderAction.Copy),
                    Key.C, KeyModifiers.Control | KeyModifiers.Alt);
        }

        var ids = nodes.Select(n => n.ChangeNumber).Distinct().ToArray();
        menu.Add(Tr("common.copyChangeNumber"), () => Copy([string.Join(", ", ids.Select(n => n == 0 ? "default" : n.ToString()))]),
            nodes.All(n => n.IsChangelist || n.IsShelf) ? Key.C : Key.None);
        if (nodes.All(n => n.ChangeNumber > 0) && currentSnapshot is { } snapshot)
            menu.Add(Tr("common.copyDescription"), () => Copy(ids.Select(n => snapshot.Changelists.First(c => c.Number == n).Description)));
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
        var cancel = P4FileReview.Button(Tr("common.cancel"));
        var remove = P4FileReview.Button(Tr("pending.deleteEmptyCl"), true);
        var actions = P4FileReview.Line(cancel, remove);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 16 };
        content.Children.Add(P4FileReview.Note(Tr("pending.deleteEmptyConfirm", change.Number)));
        content.Children.Add(new ScrollViewer { MaxHeight = 100, Content = P4FileReview.Note(change.Description) });
        content.Children.Add(actions);
        var dialog = P4FileReview.Dialog(Tr("pending.deleteEmptyCl"), content, 500, 245);
        remove.Click += (_, _) => dialog.Close(true);
        try
        {
            if (await P4FileReview.ShowAsync<bool>(owner, dialog, cancel, lifetime.Token) != true ||
                GetEditWorkspaceForCreate() != ws) return;
            await P4ChangelistSource.DeleteEmptyChangeAsync(ws, change, lifetime.Token);
            await RefreshAfterEditAsync(ws);
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = Tr("pending.deletedEmptyCl", change.Number);
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }
}
