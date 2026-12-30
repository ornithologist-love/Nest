using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private sealed record SummaryItem(P4WorkspaceRecord Workspace, PendingFileItem? Pending, P4HistoryRevision? Submitted);

    private SummaryItem? singleSummary;
    internal Action<P4SummaryEdit>? SaveSummaryEdit { get; set; }

    private void SetupSummary()
    {
        FileSummary.OpenFull += () => OpenSummaryComparison(singleSummary);
        SummaryAll.IsCheckedChanged += (_, _) => FollowSelection();
        SummaryCards.ItemTemplate = new FuncDataTemplate<SummaryItem>((item, _) =>
        {
            if (item == null) return null;
            var card = new P4DiffSummary { Height = 264 };
            card.OpenFull += () => OpenSummaryComparison(item);
            // The list virtualizes rows. A detached card cancels its print and
            // watcher, a reattached card must read the current disk file again.
            card.AttachedToVisualTree += (_, _) => ShowSummary(card, item, true);
            return card;
        });
        AttachedToVisualTree += (_, _) =>
        {
            if (SummaryDock.IsVisible) Dispatcher.UIThread.Post(FollowSelection, DispatcherPriority.Loaded);
        };
    }

    private void FollowSelection()
    {
        if (disposed) return;
        var ws = SelectedWorkspace;
        SummaryItem[] items = [];
        if (SummaryDock.IsVisible && !LocalFiles.Busy && ws != null && !openingSubmit)
        {
            if (page == Page.Pending && !LoadingBar.IsVisible && currentSnapshot?.Workspace == ws)
                items = SelectedNodes.SelectMany(SummaryFiles)
                    .DistinctBy(f => (f.DepotPath, f.IsShelved, f.ChangeNumber))
                    .Select(f => new SummaryItem(ws, f, null)).ToArray();
            else if (page == Page.Submitted)
                items = Submitted.SummaryFiles(SummaryAll.IsChecked == true)
                    .Select(f => new SummaryItem(ws, null, f)).ToArray();
        }

        singleSummary = items.Length == 1 ? items[0] : null;
        FileSummary.Reset(Tr("pending.selectForDiff"));
        FileSummary.IsVisible = items.Length <= 1;
        SummaryCount.IsVisible = items.Length > 1 || SummaryAll.IsVisible;
        SummaryCount.Text = Tr("pending.fileDiffSummary", items.Length);
        SummaryCards.IsVisible = items.Length > 1;
        SummaryCards.ItemsSource = items.Length > 1 ? items : null;
        if (items.Length > 1) SummaryCards.ScrollIntoView(0);
        if (singleSummary != null) ShowSummary(FileSummary, singleSummary, false);
    }

    private IEnumerable<PendingFileItem> SummaryFiles(PendingTreeNode node)
    {
        if (node.IsMore) return [];
        if (node.File != null) return [node.File];
        if (!node.InShelf) return node.OpenedFiles();
        var change = node.Changelist ?? currentSnapshot?.Changelists.FirstOrDefault(c => c.Number == node.ChangeNumber);
        if (change?.ShelfFiles == null) return [];
        var files = PendingPathTreeBuilder.VisibleShelfFiles(change, FilterInput.Text);
        return node.IsDirectory ? files.Where(f => f.DepotPath.StartsWith(node.FullPath + "/", StringComparison.Ordinal)) : files;
    }

    private void ShowSummary(P4DiffSummary card, SummaryItem item, bool multiple)
    {
        if (disposed || item.Workspace != SelectedWorkspace) return;
        var ws = item.Workspace;
        if (item.Pending is { } file)
            card.ShowPending(peekSource, ws, file, SaveSummaryEdit == null ? null : RestoreSummaryEdit, multiple);
        else if (item.Submitted is { } row)
            card.ShowVersions(peekSource, GetWorkDir(ws), ws.ToConnection(), row, showPath: multiple);
    }

    private void OpenSummaryComparison(SummaryItem? item)
    {
        if (disposed || item == null || item.Workspace != SelectedWorkspace) return;
        if (page == Page.Pending && item.Pending is { } file) _ = OpenPeekAsync(item.Workspace, file);
        else if (page == Page.Submitted && item.Submitted is { } row)
            ShowFileHistory(item.Workspace, row.Version.DepotPath, HistoryStart.Previous, row.Version);
    }

    private async void RestoreSummaryEdit(P4SummaryEdit edit)
    {
        if (disposed || page != Page.Pending || edit.Workspace != SelectedWorkspace ||
            SaveSummaryEdit is not { } save || openingSubmit || loadCts != null || LocalFiles.Busy) return;
        var result = await LocalFiles.RestoreSummaryEditAsync(edit, save);
        if (!disposed && SelectedWorkspace == edit.Workspace && result != null) SummaryText.Text = result;
    }
}
