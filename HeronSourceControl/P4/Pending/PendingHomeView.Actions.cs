using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private bool CanShelvePending() => CanShelvePending(SelectedNodes);

    private bool CanShelvePending(IReadOnlyList<PendingTreeNode> nodes) =>
        !disposed && CanUsePendingSelection(nodes) && currentSnapshot is { } snapshot &&
        nodes.All(n => n.ChangeNumber == nodes[0].ChangeNumber) &&
        snapshot.Changelists.Any(c => c.Number == nodes[0].ChangeNumber &&
            (c.IsDefault || P4ChangelistSource.OwnsChange(snapshot.Workspace, c)));

    private bool CanUnshelvePending() => SelectedShelf(SelectedNodes) != null;

    private PendingChangelistItem? SelectedShelf(IReadOnlyList<PendingTreeNode> nodes)
    {
        if (disposed || page != Page.Pending || onlySubmittedPaths != null || LoadingBar.IsVisible ||
            LocalFiles.Busy || openingSubmit || currentSnapshot is not { } snapshot ||
            snapshot.Workspace != SelectedWorkspace || nodes.Count == 0) return null;
        // A mixed selection must not turn a single shelved file into a whole-shelf operation.
        if (nodes is not [{ IsChangelist: true }] &&
            nodes.Any(n => !n.InShelf || n.IsMore || n.ChangeNumber != nodes[0].ChangeNumber)) return null;
        var shelf = snapshot.Changelists.FirstOrDefault(c => c.Number == nodes[0].ChangeNumber);
        if (shelf is not { HasShelf: true } || !P4ChangelistSource.OwnsChange(snapshot.Workspace, shelf)) return null;
        if (shelf.ShelfFiles != null && (nodes[0].IsChangelist || nodes[0].IsShelf) &&
            PendingPathTreeBuilder.VisibleShelfFiles(shelf, FilterInput.Text).Count == 0) return null;
        return shelf;
    }

    private Task ShelvePendingAsync() => CanShelvePending() ? ShelveAsync(SelectedPendingFiles()) : Task.CompletedTask;

    private Task UnshelvePendingAsync()
    {
        var nodes = SelectedNodes;
        return SelectedShelf(nodes) is { } shelf ? ReviewShelfAsync(shelf, nodes, false) : Task.CompletedTask;
    }

    private Task ShelveAsync(PendingFileItem[] files) =>
        RunShelfActionAsync(done => LocalFiles.ShelveAsync(peekSource, pendingService, files, done), shelf: true);

    private Task TakeSharedShelfAsync(int? preferredTarget = null) =>
        RunShelfActionAsync(done => LocalFiles.TakeSharedShelfAsync(preferredTarget, done), shelf: false);

    private Task ReviewShelfAsync(PendingChangelistItem shelf, IReadOnlyList<PendingTreeNode> nodes, bool remove,
        int? preferredTarget = null) =>
        currentSnapshot is { } snapshot
            ? RunShelfActionAsync(done => LocalFiles.ReviewShelfAsync(peekSource, snapshot, shelf, nodes,
                FilterInput.Text, remove, preferredTarget, done), shelf: false)
            : Task.CompletedTask;

    private async Task RunShelfActionAsync(Func<Action<int, string[]>, Task<string?>> run, bool shelf)
    {
        if (page != Page.Pending || GetEditWorkspaceForCreate() is not { } ws) return;
        ClosePreview();
        var cl = 0;
        string[] paths = [];
        var result = await run((number, files) => (cl, paths) = (number, files));
        if (disposed || ws != SelectedWorkspace || page != Page.Pending) return;
        if (paths.Length > 0) await RevealPendingResultAsync(ws, cl, paths, shelf);
        if (result != null && !disposed && ws == SelectedWorkspace && page == Page.Pending) SummaryText.Text = result;
    }

    private async Task ShowPendingShelfAsync(PendingTreeNode change)
    {
        var shelf = change.GetVisibleChildren().FirstOrDefault(n => n.IsShelf);
        if (shelf == null) return;
        change.IsExpanded = true;
        if (shelf.CanExpand && shelf.Changelist?.ShelfFiles != null) shelf.IsExpanded = true;
        RefreshVisibleRows(shelf);
        PendingTree.ScrollIntoView(shelf);
        await ShowPendingSummaryAsync([shelf]);
    }

    private async Task ShowPendingSummaryAsync(IReadOnlyList<PendingTreeNode> nodes)
    {
        ClosePreview();
        foreach (var node in nodes.Where(n => n is { IsShelf: true, Changelist.ShelfFiles: null }))
        {
            await LoadShelfAsync(node);
            if (disposed || page != Page.Pending || node.Changelist?.ShelfFiles == null ||
                !SelectedNodes.SequenceEqual(nodes)) return;
        }
        if (FollowDiff.IsChecked == true) FollowSelection();
        else FollowDiff.IsChecked = true;
        P4ListMenu.FocusSelection(PendingTree);
    }

    private async Task CompareWithShelfAsync(P4WorkspaceRecord ws, PendingFileItem file)
    {
        try
        {
            var files = await peekSource.ReadShelfFilesAsync(file.ChangeNumber, ws.Root, ws.ToConnection(), lifetime.Token);
            if (disposed || ws != GetEditWorkspaceForCreate() || page != Page.Pending ||
                SelectedNodes is not [{ File: { } selected }] || selected != file) return;
            var shelved = files.FirstOrDefault(f => f.DepotPath == file.DepotPath);
            if (shelved == null || shelved.IsRemoved)
                SummaryText.Text = Tr("pending.noShelfContent", file.ChangeNumber);
            else await OpenPeekAsync(ws, shelved, shelfLocal: true);
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }

    private enum PendingFolderAction { History, Explorer, Copy }

    private async Task UsePendingFolderAsync(P4WorkspaceRecord ws, PendingTreeNode node, PendingFolderAction action)
    {
        try
        {
            var target = await P4ChangelistSource.ResolveWorkspaceLocationAsync(ws, "//" + node.FullPath.Trim('/') + "/...", lifetime.Token);
            if (disposed || ws != GetEditWorkspaceForCreate() || page != Page.Pending ||
                SelectedNodes is not [var selected] || selected != node) return;
            if (target.File != null) throw new IOException(Tr("pending.folderBecameFile"));
            if (action == PendingFolderAction.History)
                ShowSubmitted(target.Folder, null);
            else if (action == PendingFolderAction.Copy)
                await P4ListMenu.CopyAsync(this, target.Folder, message => SummaryText.Text = message);
            else if (TopLevel.GetTopLevel(this) is { } top)
            {
                if (!Directory.Exists(target.Folder)) throw new IOException(Tr("pending.folderNotLocal"));
                if (!await top.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(target.Folder)))
                    throw new IOException(Tr("pending.cannotOpenFolder"));
            }
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }

    private async Task CopyPendingPathsAsync(P4WorkspaceRecord ws, IReadOnlyList<PendingTreeNode> nodes)
    {
        try
        {
            var paths = nodes.Select(n => n.File!.DepotPath).Distinct(StringComparer.Ordinal).ToArray();
            var local = new Dictionary<string, string>(StringComparer.Ordinal);
            var service = new P4WorkspaceService();
            foreach (var batch in paths.Chunk(64))
            {
                var result = await service.ResolvePathsAsync(ws, batch, lifetime.Token);
                if (disposed || ws != SelectedWorkspace || page != Page.Pending) return;
                if (!result.Success) throw new IOException(result.Detail);
                foreach (var mapping in result.Value.Where(m => !m.Unmapped))
                {
                    var path = P4ChangelistSource.WorkspacePath(ws, mapping.LocalPath);
                    if (!local.TryAdd(mapping.DepotFile, path) && !P4ChangelistSource.LocalPaths.Equals(local[mapping.DepotFile], path))
                        throw new IOException(Tr("common.multipleMappings"));
                }
            }
            if (!paths.All(local.ContainsKey)) throw new IOException(Tr("common.someNotInWorkspace"));
            await P4ListMenu.CopyAsync(this, string.Join(Environment.NewLine, paths.Select(p => local[p])),
                message => SummaryText.Text = message);
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }
}
