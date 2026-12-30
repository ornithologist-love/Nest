using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private enum DropAction { None, Move, Create, Shelve, Unshelve, Compare, Incoming }

    private readonly record struct PendingDrop(DropAction Action, string Hint, int? Number = null);

    // Keep the exact selection at mouse-down. A refresh, filter change or workspace switch
    // invalidates the gesture rather than retargeting it to a new set of paths.
    private sealed record LocalGrab(ListBox List, LocalFileRow Pressed, P4LocalFile[] Files);

    private sealed record TreeDrag(IPointer Pointer, Point Origin, PendingSnapshot Snapshot, int Version,
        PendingTreeNode? Pressed, IReadOnlyList<PendingTreeNode> Rows, Window? Owner, LocalGrab? Local = null)
    {
        public bool Started { get; set; }
        public PendingChangelistItem? Shelf { get; private set; }
        public string ShelfLabel { get; private set; } = "";
        public PendingFileItem[] Files { get; set; } = [];
        public Dictionary<int, int> Counts { get; } = [];
        public HashSet<int> Owned { get; } = [];
        public HashSet<int> MoveSources { get; } = [];
        public HashSet<PendingTreeNode> Sources { get; } = [];
        public string? Problem { get; set; }
        public Point Position { get; set; }
        public int ScrollDirection { get; set; }
        public ScrollViewer? Scroll { get; set; }

        public void Start(PendingHomeView view)
        {
            Started = true;
            Sources.UnionWith(Rows);
            foreach (var change in Snapshot.Changelists)
                if (change.IsDefault || P4ChangelistSource.OwnsChange(Snapshot.Workspace, change))
                    Owned.Add(change.Number);
            if (Local != null)
            {
                if (Local.Files.Any(f => !f.Exists)) Problem = Tr("pending.dragMissingLocal");
                return;
            }
            if (Pressed == null || Rows.Any(n => n.IsMore || n.IsChangelist || n.InShelf != Pressed.InShelf))
            {
                Problem = Tr("pending.dragOpenedOrShelf");
                return;
            }
            if (Rows.Any(n => !Owned.Contains(n.ChangeNumber)))
            {
                Problem = Tr("pending.dragOwnFilesOnly");
                return;
            }
            if (Pressed.InShelf)
            {
                if (Rows.Any(n => n.ChangeNumber != Pressed.ChangeNumber))
                {
                    Problem = Tr("pending.dragOneShelf");
                    return;
                }
                Shelf = view.SelectedShelf(Rows);
                if (Shelf == null) Problem = Tr("pending.noMatchingShelfFiles");
                else
                {
                    ShelfLabel = $"CL {Shelf.Number}";
                    if (Shelf.ShelfFiles != null)
                    {
                        var count = Rows.SelectMany(view.SummaryFiles).DistinctBy(f => f.DepotPath, StringComparer.Ordinal).Count();
                        if (count == 0) Problem = Tr("pending.noMatchingShelfFiles");
                        ShelfLabel += Tr("pending.shelfFilesSuffix", count);
                    }
                }
                return;
            }
            Files = Rows.SelectMany(n => n.OpenedFiles()).DistinctBy(f => f.DepotPath, StringComparer.Ordinal).ToArray();
            if (Files.Length == 0) Problem = Tr("pending.noMatchingOpenedFiles");
            foreach (var file in Files)
            {
                Counts[file.ChangeNumber] = Counts.GetValueOrDefault(file.ChangeNumber) + 1;
                if (file.Action is "move/add" or "move/delete") MoveSources.Add(file.ChangeNumber);
            }
        }

        public PendingDrop Target(PendingTreeNode? row)
        {
            if (Problem != null) return new(DropAction.None, Problem);
            if (row == null || row.IsMore)
                return new(DropAction.None, Tr("pending.dropHint"));
            if (!Owned.Contains(row.ChangeNumber)) return new(DropAction.None, Tr("pending.targetNotOwned"));
            var number = row.ChangeNumber;
            if (Local != null)
                return row.InShelf ? new(DropAction.None, Tr("pending.dropPendingNotShelf"))
                    : new(DropAction.Incoming, FileDropHint(number), number);
            var label = number == 0 ? "default" : $"CL {number}";
            if (row.InShelf)
            {
                if (row.IsShelf && Shelf == null && Counts.Count == 1 && Counts.ContainsKey(number))
                    return new(DropAction.Shelve, Tr("pending.shelveToCount", label, Files.Length), number);
                return new(DropAction.None, Shelf == null ? Tr("pending.dropSameShelfTitle") : Tr("pending.dropPendingOrOpened"));
            }
            if (Shelf != null)
            {
                if (Rows is [{ File: { } source }] && row.File is { } local && source.DepotPath == local.DepotPath)
                {
                    if (source.IsRemoved || local.IsRemoved || !P4ChangelistSource.CanPreview(source) ||
                        !P4ChangelistSource.CanPreview(local))
                        return new(DropAction.None, Tr("pending.cannotCompareDropTitle"));
                    return new(DropAction.Compare, Tr("pending.compareShelfLocal", source.FileName), number);
                }
                return new(DropAction.Unshelve, Tr("pending.unshelveFromTo", ShelfLabel, label), number);
            }
            var count = Files.Length - Counts.GetValueOrDefault(number);
            var paired = MoveSources.Count > (MoveSources.Contains(number) ? 1 : 0)
                ? Tr("pending.renameMovesPair") : "";
            return count == 0 ? new(DropAction.None, Tr("pending.alreadyInTarget", label))
                : new(DropAction.Move, Tr("pending.moveToCount", label, count, paired), number);
        }
    }

    private TreeDrag? treeDrag;
    private readonly DispatcherTimer dragScroll = new();
    private Button[] dragButtons = [];

    private void SetupPendingDrag()
    {
        dragButtons = [PendingMode, NewChangelistButton, MovePendingButton, ShelvePendingButton, UnshelvePendingButton];
        PendingTree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        LocalFiles.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnTreePointerReleased, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) => HandleDragKey(e), RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, e) =>
        {
            if (treeDrag?.Pointer == e.Pointer && e.Pointer.Captured != this) EndTreeDrag();
        };
        DetachedFromVisualTree += (_, _) => EndTreeDrag();
        dragScroll.Tick += OnDragScroll;
    }

    internal bool HandleDragKey(KeyEventArgs e)
    {
        if (treeDrag is not { Started: true }) return false;
        if (e.Key == Key.Escape) EndTreeDrag();
        e.Handled = true;
        return true;
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EndTreeDrag();
        var buttons = e.GetCurrentPoint(PendingTree).Properties;
        if (!buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed || e.KeyModifiers != KeyModifiers.None ||
            e.ClickCount != 1 || e.Source is not Visual visual || visual.FindAncestorOfType<Button>(includeSelf: true) != null ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } item ||
            GetEditWorkspaceForCreate() == null || currentSnapshot is not { } snapshot)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (localMode && LocalFiles.CanStartDrop && item.DataContext is LocalFileRow local &&
            item.FindAncestorOfType<ListBox>() is { } list)
        {
            var chosen = list.SelectedItems?.Contains(local) == true
                ? list.SelectedItems.OfType<LocalFileRow>().Select(r => r.File).ToArray() : [local.File];
            if (chosen.Length > 1) { item.Focus(); e.Handled = true; }
            if (owner != null) owner.Deactivated += OnDragDeactivated;
            treeDrag = new(e.Pointer, e.GetPosition(this), snapshot, visibleRowsVersion, null, [], owner,
                new(list, local, chosen));
            return;
        }
        if (page != Page.Pending || item.DataContext is not PendingTreeNode node || node.IsChangelist || node.IsMore) return;
        // ListBox would otherwise select only the pressed row before the drag threshold.
        var selected = SelectedNodes;
        if (!selected.Contains(node)) selected = [node];
        if (selected.Count > 1)
        {
            item.Focus();
            e.Handled = true;
        }
        if (owner != null) owner.Deactivated += OnDragDeactivated;
        treeDrag = new(e.Pointer, e.GetPosition(this), snapshot, visibleRowsVersion, node, selected, owner);
    }

    private bool StillCurrent(TreeDrag drag) =>
        GetEditWorkspaceForCreate() != null && ReferenceEquals(drag.Snapshot, currentSnapshot) &&
        drag.Version == visibleRowsVersion &&
        (drag.Local != null && localMode && LocalFiles.CanStartDrop ||
            page == Page.Pending && PendingTree.IsEffectivelyEnabled && PendingTree.IsEffectivelyVisible &&
            FilterInput.Text == appliedFilter);

    private void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (treeDrag is not { } drag || drag.Pointer != e.Pointer) return;
        if (!StillCurrent(drag) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndTreeDrag();
            return;
        }
        drag.Position = e.GetPosition(this);
        if (!drag.Started)
        {
            var delta = drag.Position - drag.Origin;
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
            e.Pointer.Capture(this);
            if (!ReferenceEquals(drag, treeDrag) || e.Pointer.Captured != this) { EndTreeDrag(); return; }
            drag.Start(this);
            if (drag.Local == null) drag.Scroll = TreeScroller();
            PendingTree.Classes.Add("dragging");
            foreach (var button in dragButtons)
                button.Classes.Set("dropTarget", button.IsEffectivelyEnabled && ButtonDrop(drag, button).Action != DropAction.None);
            DragHint.IsVisible = true;
        }
        e.Handled = true;
        if (drag.Local != null && localMode && drag.Problem == null && HitDragTarget(drag.Position).Tool == PendingMode)
        {
            // Show the current snapshot without starting a refresh under the pointer.
            page = Page.Pending;
            UpdateMode();
            UpdateLayout();
            drag.Scroll = TreeScroller();
        }
        UpdateDragFeedback(drag);
        var p = e.GetPosition(PendingTree);
        var size = PendingTree.Bounds.Size;
        var direction = !new Rect(size).Contains(p) || drag.Scroll == null || drag.Problem != null ? 0 :
            p.Y < 24 ? -1 : p.Y >= size.Height - 24 ? 1 : 0;
        if (direction == drag.ScrollDirection) return;
        drag.ScrollDirection = direction;
        dragScroll.Stop();
        if (direction == 0) return;
        // Give an intentional drop on the first or last visible row priority over scrolling.
        dragScroll.Interval = TimeSpan.FromMilliseconds(260);
        dragScroll.Start();
    }

    private ScrollViewer? TreeScroller() => PendingTree.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private PendingDrop ButtonDrop(TreeDrag drag, Button button)
    {
        if (drag.Problem != null) return new(DropAction.None, drag.Problem);
        if (drag.Local != null)
        {
            if (button == PendingMode) return new(DropAction.Incoming, FileDropHint(null));
            if (button == NewChangelistButton) return new(DropAction.Incoming, FileDropHint(-1), -1);
            return new(DropAction.None, Tr("pending.dropPendingOrNew"));
        }
        if (button == NewChangelistButton)
            return drag.Shelf != null ? new(DropAction.Unshelve, Tr("pending.unshelveToNew", drag.ShelfLabel), -1)
                : new(DropAction.Create, Tr("pending.createAndMove", drag.Files.Length));
        if (button == MovePendingButton && drag.Shelf == null)
            return new(DropAction.Move, Tr("pending.chooseTargetForCount", drag.Files.Length));
        if (button == ShelvePendingButton && drag.Shelf == null && drag.Counts.Count == 1)
            return new(DropAction.Shelve, Tr("pending.shelveCount", drag.Files.Length));
        if (button == UnshelvePendingButton && drag.Shelf != null)
            return new(DropAction.Unshelve, Tr("pending.unshelveLabel", drag.ShelfLabel));
        return new(DropAction.None, Tr("pending.selectionUnsupported"));
    }

    private (PendingTreeNode? Row, Button? Tool) HitDragTarget(Point point)
    {
        var hit = this.InputHitTest(point) as Visual;
        var button = hit?.FindAncestorOfType<Button>(includeSelf: true);
        if (button is { IsEffectivelyEnabled: true } && dragButtons.Contains(button))
            return (null, button);
        var item = hit?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        return (item != null && item.FindAncestorOfType<ListBox>() == PendingTree ? item.DataContext as PendingTreeNode : null, null);
    }

    private void UpdateDragFeedback(TreeDrag drag)
    {
        var (hover, tool) = HitDragTarget(drag.Position);
        var target = tool != null ? ButtonDrop(drag, tool) : drag.Local != null && localMode
            ? new PendingDrop(DropAction.None, drag.Problem ?? Tr("pending.selectedDragHint", drag.Local.Files.Length))
            : drag.Target(hover);
        var valid = target.Action != DropAction.None;
        DragHint.Text = Tr("pending.escCancel", target.Hint);
        DragHint.Classes.Set("blocked", !valid);
        foreach (var button in dragButtons) button.Classes.Set("activeTarget", button == tool && valid);
        // Auto-scrolling reuses containers. Reapply the state to realized rows only.
        foreach (var item in PendingTree.GetRealizedContainers())
        {
            if (item.DataContext is not PendingTreeNode row) continue;
            item.Classes.Set("dragSource", drag.Sources.Contains(row));
            item.Classes.Set("dropTarget", (row.IsChangelist || row.IsShelf) &&
                drag.Target(row).Action != DropAction.None);
            item.Classes.Set("activeTarget", valid && tool == null && (row == hover ||
                row.IsChangelist && row.ChangeNumber == target.Number && target.Action is DropAction.Move or DropAction.Unshelve or DropAction.Incoming));
        }
    }

    private void OnDragScroll(object? sender, EventArgs e)
    {
        if (treeDrag is not { Started: true, Scroll: { } scroll } drag || !StillCurrent(drag))
        {
            EndTreeDrag();
            return;
        }
        if (dragScroll.Interval.TotalMilliseconds > 60) dragScroll.Interval = TimeSpan.FromMilliseconds(60);
        var before = scroll.Offset;
        if (drag.ScrollDirection < 0) scroll.LineUp();
        else scroll.LineDown();
        if (before == scroll.Offset) dragScroll.Stop();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(treeDrag, drag)) UpdateDragFeedback(drag);
        }, DispatcherPriority.Loaded);
    }

    private async void OnTreePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (treeDrag is not { } drag || drag.Pointer != e.Pointer) return;
        var (row, tool) = HitDragTarget(e.GetPosition(this));
        var current = StillCurrent(drag);
        EndTreeDrag();
        if (!current || e.InitialPressMouseButton != MouseButton.Left) return;
        if (!drag.Started && drag.Local is { } local)
        {
            if (local.Files.Length > 1 && e.Source is Visual source &&
                ReferenceEquals(source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext, local.Pressed))
            {
                e.Handled = true;
                local.List.SelectedItem = local.Pressed;
            }
            return;
        }
        if (!drag.Started)
        {
            if (row == null || row != drag.Pressed) return;
            if (drag.Rows.Count > 1)
            {
                e.Handled = true;
                PendingTree.SelectedItem = row;
            }
            if (row.File is { } file && !SummaryDock.IsVisible && (!Embedded || Peek.IsVisible))
                _ = OpenPeekAsync(drag.Snapshot.Workspace, file);
            else if (row is { IsShelf: true, Changelist.ShelfFiles: null }) _ = LoadShelfAsync(row);
            return;
        }
        e.Handled = true;
        var drop = tool == null ? drag.Target(row) : ButtonDrop(drag, tool);
        switch (drop.Action)
        {
            case DropAction.Incoming when drag.Local != null:
                await ReviewFileDropAsync(drag.Snapshot.Workspace, drag.Local.Files.Select(f => f.Path).ToArray(), drop.Number);
                break;
            case DropAction.Move:
                await MoveSelectedFilesAsync(drag.Files.Where(f => f.ChangeNumber != drop.Number).ToArray(), drop.Number);
                break;
            case DropAction.Create:
                await CreateChangelistAsync(drag.Files);
                break;
            case DropAction.Shelve:
                await ShelveAsync(drag.Files);
                break;
            case DropAction.Unshelve:
                await ReviewShelfAsync(drag.Shelf!, drag.Rows, false, drop.Number);
                break;
            case DropAction.Compare:
                await OpenPeekAsync(drag.Snapshot.Workspace, drag.Pressed!.File!, shelfLocal: true);
                break;
        }
    }

    private void OnDragDeactivated(object? sender, EventArgs e) => EndTreeDrag();

    private void EndTreeDrag()
    {
        if (treeDrag is not { } drag) return;
        treeDrag = null;
        if (drag.Owner != null) drag.Owner.Deactivated -= OnDragDeactivated;
        if (!drag.Started) return;
        dragScroll.Stop();
        DragHint.IsVisible = false;
        PendingTree.Classes.Remove("dragging");
        foreach (var button in dragButtons)
        {
            button.Classes.Remove("dropTarget");
            button.Classes.Remove("activeTarget");
        }
        if (drag.Pointer.Captured == this) drag.Pointer.Capture(null);
        if (drag.Local != null && !disposed && page == Page.Pending && SelectedWorkspace == drag.Snapshot.Workspace)
        {
            page = Page.Files;
            UpdateMode();
            if (IsEffectivelyVisible && drag.Owner?.IsActive == true) LocalFiles.FocusList();
        }
    }
}
