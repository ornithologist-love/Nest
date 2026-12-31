using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Collections;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView : UserControl, IDisposable
{
    private readonly P4PendingService pendingService = new();
    private readonly List<P4WorkspaceRecord> workspaces = [];
    private readonly AvaloniaList<PendingTreeNode> visibleRows = [];
    private int visibleRowsVersion;
    private CancellationTokenSource? loadCts;
    private PendingSnapshot? currentSnapshot;
    private PendingViewMode viewMode = PendingViewMode.Tree;
    private string? preferredWorkspaceName;
    private bool suppressWorkspaceSelection;
    private bool openingSubmit;
    private readonly CancellationTokenSource lifetime = new();
    private enum Page { Files, Pending, Submitted }
    private Page page = Page.Pending;
    private bool localMode => page == Page.Files;
    private bool disposed;

    public PendingHomeView()
    {
        InitializeComponent();
        LocalFiles.AttachTree(Folders, ShowFiles);
        ConnectLocalFiles();
        ConnectFileDrops();
        PendingTree.ItemsSource = visibleRows;
        PendingTree.AddHandler(PointerPressedEvent, OnPendingRangePointer, RoutingStrategies.Tunnel);
        PendingTree.AddHandler(PointerReleasedEvent, OnPendingRangePointer, RoutingStrategies.Tunnel);
        PendingTree.AddHandler(KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Tunnel);
        P4ListMenu.Attach(PendingTree, BuildPendingMenu);
        SetupPendingDrag();
        PendingTree.DoubleTapped += OnTreeDoubleTapped;
    }

    internal event Action<P4WorkspaceRecord, int, string?>? OpenChangelistRequested;
    internal event Action<string?, PendingViewMode>? PreferencesChanged;

    internal P4WorkspaceRecord? SelectedWorkspace => WorkspacePicker.SelectedItem as P4WorkspaceRecord;
    internal PendingViewMode ViewMode => viewMode;

    internal Task ShowWorkspaceAsync(P4WorkspaceRecord workspace)
    {
        if (LocalFiles.Busy || openingSubmit) return Task.CompletedTask;
        BindWorkspace(workspace);
        return RefreshPendingAsync();
    }

    internal void BindWorkspace(P4WorkspaceRecord workspace)
    {
        CancelPendingLoad();
        WorkspacePicker.IsVisible = StatusDiscoverButton.IsVisible = false;
        page = Page.Pending;
        PopulateWorkspaces([workspace, .. workspaces.Where(w => (w.P4Port, w.P4User, w.Name) !=
            (workspace.P4Port, workspace.P4User, workspace.Name))], workspace.Name);
    }

    internal void ApplyPreferences(string? workspaceName, PendingViewMode mode)
    {
        preferredWorkspaceName = workspaceName;
        SetViewMode(mode, notify: false);
    }

    internal async Task InitializeAsync()
    {
        if (disposed) return;
        if (SelectedWorkspace != null)
        {
            await RefreshPendingAsync();
            return;
        }
        await DiscoverWorkspacesAndRefreshAsync();
    }

    internal Func<P4WorkspaceRecord, SessionMemory<PendingPreferences>>? PreferenceStore { get; set; }
    private SessionMemory<PendingPreferences>? preferenceStore;
    private PendingPreferences preferences = new();
    private GridLength expandedFolderWidth = new(222);

    private void SavePreferences(PendingPreferences value)
    {
        preferences = value;
        preferenceStore?.Save(value);
    }

    private static string ExpansionKey(PendingTreeNode node) =>
        $"{node.ChangeNumber}:{node.Kind}:{node.InShelf}:{node.FullPath}";

    private bool RememberExpansion => string.IsNullOrWhiteSpace(appliedFilter) && onlySubmittedPaths == null;

    private void RestoreExpansion(PendingTreeNode node)
    {
        if (!node.CanExpand || node.IsShelf && node.Changelist?.ShelfFiles == null) return;
        if (preferences.Overrides?.TryGetValue(ExpansionKey(node), out var expanded) == true)
            node.IsExpanded = expanded;
        else if (node.IsChangelist)
            node.IsExpanded = preferences.Expanded && !node.IsShelfOnly;
        if (node.IsExpanded)
            foreach (var child in node.GetVisibleChildren()) RestoreExpansion(child);
    }

    private void OnToggleFolders(object? sender, RoutedEventArgs e)
    {
        SavePreferences(preferences with { FoldersVisible = !TreePanel.IsVisible });
        SetFoldersVisible(preferences.FoldersVisible);
    }

    private void SetFoldersVisible(bool expand)
    {
        if (TreePanel.IsVisible == expand) return;
        var columns = WorkspaceLayout.ColumnDefinitions;
        if (!expand) expandedFolderWidth = columns[0].Width;
        columns[0].MinWidth = expand ? 140 : 0;
        columns[0].Width = expand ? expandedFolderWidth : new GridLength(0);
        columns[1].Width = new GridLength(expand ? 5 : 0);
        TreePanel.IsVisible = TreeSplitter.IsVisible = expand;
        ToggleFolders.Classes.Set("active", expand);
        var label = expand ? Tr("pending.collapseWorkspaceTree") : Tr("pending.expandWorkspaceTree");
        Avalonia.Automation.AutomationProperties.SetName(ToggleFolders, label);
        ToolTip.SetTip(ToggleFolders, label);
    }

    private void OnExpandFolder(object? sender, RoutedEventArgs e) => LocalFiles.OnExpandFolder(sender, e);

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (Folders.IsKeyboardFocusWithin && e.KeyModifiers == KeyModifiers.None && LocalFiles.FolderKey(e.Key)) return true;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && Peek.IsVisible && e.Source is not TextBox)
        {
            ClosePreview();
            FocusCurrentList();
            return true;
        }
        if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
        {
            if (RefreshButton.IsEnabled) OnRefreshClick(null, e);
            return true;
        }
        if (LocalFiles.IsVisible)
        {
            if (Peek.IsKeyboardFocusWithin) return false;
            if (e.Key == Key.N && e.KeyModifiers == KeyModifiers.Control && GetEditWorkspaceForCreate() != null)
            {
                _ = CreateChangelistAsync([]);
                return true;
            }
            return LocalFiles.HandleShortcut(e);
        }
        if (Submitted.IsVisible) return !Peek.IsKeyboardFocusWithin && Submitted.HandleShortcut(e);
        if (page != Page.Pending || Peek.IsKeyboardFocusWithin || e.KeyModifiers != KeyModifiers.Control) return false;
        if (e.Key == Key.F)
        {
            FilterInput.Focus();
            FilterInput.SelectAll();
            return true;
        }
        if (e.Key == Key.N && !PendingTree.IsKeyboardFocusWithin && !FilterInput.IsKeyboardFocusWithin &&
            e.Source is not TextBox && PendingTree.SelectedIndex < 0 && GetEditWorkspaceForCreate() != null)
        {
            _ = CreateChangelistAsync([]);
            return true;
        }
        if (e.Key == Key.Enter && PendingSubmit.IsEnabled && PendingTree.IsKeyboardFocusWithin)
        {
            OnPendingSubmit(null, e);
            return true;
        }
        return false;
    }

    private void PopulateWorkspaces(IReadOnlyList<P4WorkspaceRecord> items, string? selectName)
    {
        suppressWorkspaceSelection = true;
        try
        {
            workspaces.Clear();
            workspaces.AddRange(items);
            WorkspacePicker.ItemsSource = null;
            WorkspacePicker.ItemsSource = workspaces;

            var target = !string.IsNullOrWhiteSpace(selectName)
                ? workspaces.FirstOrDefault(w => string.Equals(w.Name, selectName, StringComparison.OrdinalIgnoreCase))
                : null;
            target ??= workspaces.FirstOrDefault(w => w.IsDefault) ?? workspaces.FirstOrDefault();
            WorkspacePicker.SelectedItem = target;
            UpdateWorkspaceMeta(target);
        }
        finally
        {
            suppressWorkspaceSelection = false;
        }
    }

    private void UpdateWorkspaceMeta(P4WorkspaceRecord? ws)
    {
        if (submitCheck?.Workspace != ws) ClearSubmitNotice();
        if (page == Page.Submitted) page = Page.Pending;
        Submitted.Reset();
        preferenceStore = ws == null ? null : PreferenceStore?.Invoke(ws);
        preferences = preferenceStore?.Load() ?? new PendingPreferences(List: viewMode == PendingViewMode.List);
        viewMode = preferences.List ? PendingViewMode.List : PendingViewMode.Tree;
        LocalFiles.Bind(ws);
        UpdateMode();
        if (ws == null)
        {
            WorkspaceMetaText.Text = Tr("pending.noWorkspace");
            ToolTip.SetTip(WorkspacePicker, null);
            return;
        }

        var user = string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User;
        WorkspaceMetaText.Text = string.IsNullOrWhiteSpace(user) ? ws.Root : $"{user}   ·   {ws.Root}";
        ToolTip.SetTip(WorkspacePicker, $"{ws.Name}\n{ws.Root}\n{ws.P4Port}");
    }

    private async Task DiscoverWorkspacesAndRefreshAsync()
    {
        if (disposed) return;
        CancelPendingLoad();
        ClosePreview();
        CancelShelfRead();
        var cts = new CancellationTokenSource();
        loadCts = cts;
        SetLoading(true, Tr("pending.discoveringWorkspaces"));
        try
        {
            var currentSelected = SelectedWorkspace?.Name ?? preferredWorkspaceName;
            var discovered = await pendingService.DiscoverWorkspacesAsync(cts.Token);
            if (disposed || cts.IsCancellationRequested) return;
            PopulateWorkspaces(discovered, currentSelected);
            if (workspaces.Count == 0)
            {
                ShowOverlay(Tr("pending.noLocalWorkspace"), Tr("pending.confirmP4VLogin"));
                return;
            }
            await RefreshWorkspaceAsync(SelectedWorkspace!, cts);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (disposed || cts.IsCancellationRequested) return;
            ShowOverlay(Tr("pending.cannotDiscoverWorkspace"), ex.GetBaseException().Message);
        }
        finally
        {
            if (ReferenceEquals(loadCts, cts))
            {
                loadCts = null;
                SetLoading(false);
            }
            cts.Dispose();
        }
    }

    internal async Task RefreshPendingAsync(string? locateDepot = null)
    {
        if (disposed) return;
        if (SelectedWorkspace is not { } ws)
        {
            await DiscoverWorkspacesAndRefreshAsync();
            return;
        }
        CancelPendingLoad();
        ClosePreview();
        CancelShelfRead();
        var cts = new CancellationTokenSource();
        loadCts = cts;
        try
        {
            await RefreshWorkspaceAsync(ws, cts);
            if (cts.IsCancellationRequested) return;
            if (locateDepot != null && page == Page.Pending && currentSnapshot?.Workspace == ws &&
                PendingTree.SelectedIndex < 0 && !FilterInput.IsKeyboardFocusWithin)
                RevealPendingFile(locateDepot);
            if (SubmitNotice.IsVisible) await UpdateSubmitResultAsync();
        }
        finally
        {
            if (ReferenceEquals(loadCts, cts))
            {
                loadCts = null;
                SetLoading(false);
            }
            cts.Dispose();
        }
    }

    private async Task<PendingSnapshot> ReadPendingAsync(P4WorkspaceRecord workspace, CancellationToken token)
    {
        var snapshot = await pendingService.LoadPendingWithShelvesAsync(workspace, token);
        if (disposed || page != Page.Pending) return snapshot;
        snapshot = await P4ChangelistSource.WithOpenStatusAsync(snapshot, token);
        if (disposed || currentSnapshot?.Workspace != workspace) return snapshot;
        // Refresh the contents of expanded shelves only. Never reuse old digests after F5.
        var expanded = visibleRows.Where(n => n.Kind == PendingNodeKind.Shelf && n.IsExpanded)
            .Select(n => n.ChangeNumber).ToHashSet();
        if (expanded.Count == 0) return snapshot;
        var changes = snapshot.Changelists.ToArray();
        for (var i = 0; i < changes.Length; i++)
        {
            if (!changes[i].HasShelf || !expanded.Contains(changes[i].Number)) continue;
            try
            {
                var files = await peekSource.ReadShelfFilesAsync(changes[i].Number, GetWorkDir(workspace),
                    workspace.ToConnection(), token);
                changes[i] = changes[i] with { ShelfFiles = files };
            }
            catch (IOException error) { snapshot = snapshot with { ShelfWarning = error.Message }; }
        }
        return snapshot with { Changelists = changes };
    }

    private async Task LoadPendingForWorkspaceAsync(P4WorkspaceRecord workspace, CancellationTokenSource cts)
    {
        if (currentSnapshot?.Workspace != workspace)
        {
            currentSnapshot = null;
            roots = [];
            visibleRows.Clear();
            UpdateTreeTools();
        }
        SetLoading(true, Tr("pending.readingPendingList", workspace.Name));
        HideOverlay();
        try
        {
            var snapshot = await ReadPendingAsync(workspace, cts.Token);
            if (disposed || cts.IsCancellationRequested) return;
            currentSnapshot = snapshot;
            RebuildTree();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (disposed || cts.IsCancellationRequested) return;
            currentSnapshot = null;
            roots = [];
            visibleRows.Clear();
            UpdateTreeTools();
            LocalFiles.SetChangelists(null);
            PendingMode.Content = Tr("pending.pending");
            SummaryText.Text = Tr("pending.pendingReadFailed");
            SummaryText.SetCurrentValue(ToolTip.TipProperty, ex.GetBaseException().Message);
            ShowOverlay(Tr("pending.pendingReadFailedTitle"), ex.GetBaseException().Message);
        }
    }

    private IReadOnlyList<PendingTreeNode> roots = [];

    private void RefreshVisibleRows(PendingTreeNode? select = null, bool keepViewport = false)
    {
        var scroll = keepViewport ? PendingTree.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() : null;
        var offset = scroll?.Offset;
        var version = ++visibleRowsVersion;
        var visible = PendingPathTreeBuilder.FlattenVisible(roots);
        if (keepViewport && select == null) select = PendingTree.SelectedItem as PendingTreeNode;
        if (select != null && !visible.Contains(select)) select = null;

        // Keep ListBox containers and selection alive when files arrive under an expanded row.
        var first = 0;
        while (first < visibleRows.Count && first < visible.Count && ReferenceEquals(visibleRows[first], visible[first])) first++;
        var oldEnd = visibleRows.Count;
        var newEnd = visible.Count;
        while (oldEnd > first && newEnd > first && ReferenceEquals(visibleRows[oldEnd - 1], visible[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }
        if (oldEnd > first) visibleRows.RemoveRange(first, oldEnd - first);
        if (newEnd > first) visibleRows.InsertRange(first, visible.Skip(first).Take(newEnd - first));
        UpdateTreeTools();
        if (select != null && !ReferenceEquals(PendingTree.SelectedItem, select)) PendingTree.SelectedItem = select;
        if (scroll != null && offset is { } previousOffset)
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && visibleRowsVersion == version)
                    scroll.Offset = previousOffset;
            }, DispatcherPriority.Loaded);
    }

    private static (int Change, PendingNodeKind Kind, string Path, bool Shelf) RowKey(PendingTreeNode n, bool shelf) =>
        (n.ChangeNumber, n.Kind, n.FullPath, shelf);

    private string? appliedFilter;
    private void RebuildTree(bool retain = true)
    {
        if (currentSnapshot is not { } snapshot)
        {
            roots = [];
            visibleRows.Clear();
            UpdateTreeTools();
            return;
        }

        var state = retain ? visibleRows.Where(n => n.CanExpand && !n.IsMore)
            .ToDictionary(n => RowKey(n, n.InShelf), n => (n.IsExpanded, n.PageLimit, n.IsShelfOnly)) : null;
        // Clearing a filter must not turn a selected subset into a selected whole CL.
        var changedScope = !retain || appliedFilter != FilterInput.Text;
        var selected = SelectedNodes.Where(n => !n.IsMore && (!changedScope || n.IsFile))
            .Select(n => RowKey(n, n.InShelf)).ToHashSet();
        var focus = PendingTree.IsKeyboardFocusWithin;
        appliedFilter = FilterInput.Text;
        roots = PendingPathTreeBuilder.Build(snapshot.Changelists, viewMode, appliedFilter, onlySubmittedPaths);
        if (RememberExpansion)
            foreach (var root in roots) RestoreExpansion(root);
        if (state?.Count > 0)
            foreach (var root in roots) RestoreExpanded(root, false);
        RefreshVisibleRows(keepViewport: retain);
        if (selected.Count > 0 || changedScope)
            P4ListMenu.RestoreSelection<PendingTreeNode>(PendingTree, n => selected.Contains(RowKey(n, n.InShelf)));
        if (focus) P4ListMenu.FocusSelection(PendingTree);

        void RestoreExpanded(PendingTreeNode node, bool shelf)
        {
            shelf |= node.Kind == PendingNodeKind.Shelf;

            if (node.CanExpand && state!.TryGetValue(RowKey(node, shelf), out var saved))
            {
                node.PageLimit = saved.PageLimit;
                if (node.IsShelfOnly == saved.IsShelfOnly && !(changedScope && node.IsShelfOnly))
                    node.IsExpanded = saved.IsExpanded && !(node.Kind == PendingNodeKind.Shelf && node.Changelist?.ShelfFiles == null);
            }
            if (node.IsExpanded)
                foreach (var child in node.GetVisibleChildren()) RestoreExpanded(child, shelf);
        }

        UpdatePendingSummary(snapshot);
    }

    private void UpdatePendingSummary(PendingSnapshot snapshot)
    {
        PendingMode.Content = Tr("pending.pendingCount", snapshot.TotalFiles);
        LocalFiles.SetChangelists(snapshot);
        UpdateSubmitButton();
        var clCount = snapshot.Changelists.Count;
        var fileCount = snapshot.TotalFiles;
        var modeLabel = viewMode == PendingViewMode.Tree ? Tr("pending.tree") : Tr("common.list");
        var shelfCount = snapshot.Changelists.Count(cl => cl.HasShelf);
        var unread = snapshot.Changelists.Count(cl => cl.HasShelf && cl.ShelfFiles == null);
        SearchShelvesButton.IsVisible = page == Page.Pending && onlySubmittedPaths == null && unread > 0 &&
            !string.IsNullOrWhiteSpace(appliedFilter);
        SummaryText.Text = snapshot.ShelfWarning != null
            ? Tr("pending.shelfStatusFailed", clCount)
            : page != Page.Pending ? (fileCount > 0 ? Tr("pending.filesPending", fileCount) : Tr("pending.noPendingFiles"))
            : Tr("pending.pendingSummary", clCount, fileCount, shelfCount, modeLabel);
        if (page == Page.Pending && (onlySubmittedPaths != null || !string.IsNullOrWhiteSpace(appliedFilter)))
        {
            var label = onlySubmittedPaths == null ? Tr("pending.filteredPending") : Tr("pending.stillOpenThisSubmit");
            SummaryText.Text = Tr("pending.filteredFileCount", label, roots.Sum(n => n.MatchedFiles.Count), fileCount);
            if (onlySubmittedPaths == null && shelfCount > 0)
            {
                SummaryText.Text += Tr("pending.shelfFileCount", roots.Sum(n => n.MatchedShelfCount));
                if (unread > 0) SummaryText.Text += Tr("pending.unreadShelves", unread);
            }
            if (snapshot.ShelfWarning != null) SummaryText.Text += Tr("pending.shelfStatusFailedSuffix");
        }
        if (page == Page.Pending && snapshot.StatusWarning != null) SummaryText.Text += Tr("pending.lockStatusUnknown");
        if ((snapshot.ShelfWarning ?? snapshot.StatusWarning) is { } warning)
            SummaryText.SetCurrentValue(ToolTip.TipProperty, warning);

        if (page == Page.Pending && roots.Count == 0 && !string.IsNullOrWhiteSpace(FilterInput.Text))
            ShowOverlay(Tr("pending.noMatches"), Tr("pending.noMatchDetail", FilterInput.Text.Trim()));
        else
            HideOverlay();
    }

    private void SetViewMode(PendingViewMode mode, bool notify)
    {
        viewMode = mode;
        RebuildTree();
        if (!notify) return;
        SavePreferences(preferences with { List = mode == PendingViewMode.List });
        PreferencesChanged?.Invoke(SelectedWorkspace?.Name, viewMode);
    }


    internal Action<Window, PendingSnapshot, int, PendingFileItem?>? ReviewRequested { get; set; }

    private bool OpenReview(PendingTreeNode node)
    {
        if (disposed || loadCts != null || currentSnapshot is not { } snapshot ||
            !ReferenceEquals(snapshot.Workspace, SelectedWorkspace) || node.IsMore) return false;
        if (ReviewRequested == null || TopLevel.GetTopLevel(this) is not Window owner)
            return TryOpenDiffForNode(node);
        ReviewRequested(owner, snapshot, node.ChangeNumber, node.File);
        return true;
    }

    private bool TryOpenDiffForNode(PendingTreeNode node)
    {
        if (node.IsMore || loadCts != null || currentSnapshot is not { } snapshot ||
            !ReferenceEquals(snapshot.Workspace, SelectedWorkspace))
            return false;

        var ws = snapshot.Workspace;
        if (node.Kind == PendingNodeKind.Changelist && node.Changelist is { HasShelf: true, Files.Count: 0 })
        {
            OpenChangelistRequested?.Invoke(ws, node.ChangeNumber, null);
            return true;
        }
        if (node.InShelf)
        {
            if (node.Kind == PendingNodeKind.Shelf && node.Changelist is { ShelfFiles: null })
                _ = LoadShelfAsync(node);
            else if (node.File is { } shelfFile)
                _ = OpenPeekAsync(ws, shelfFile);
            else if (node.FindFirstDepotPath() is { } first &&
                     snapshot.Changelists.FirstOrDefault(cl => cl.Number == node.ChangeNumber)?.ShelfFiles
                        ?.FirstOrDefault(f => f.DepotPath == first) is { } firstFile)
                _ = OpenPeekAsync(ws, firstFile);
            else
                return false;
            return true;
        }

        var targetDepotPath = node.Kind switch
        {
            PendingNodeKind.File => node.File?.DepotPath,
            PendingNodeKind.Folder => node.FindFirstDepotPath(),
            PendingNodeKind.Changelist => node.FindFirstDepotPath(),
            _ => null,
        };
        if (node.Kind == PendingNodeKind.Changelist && node.Changelist is { Files.Count: 0 })
            return false;

        OpenChangelistRequested?.Invoke(ws, node.ChangeNumber, targetDepotPath);
        return true;
    }

    private void OnWorkspaceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (suppressWorkspaceSelection || disposed) return;
        var ws = SelectedWorkspace;
        preferredWorkspaceName = ws?.Name;
        UpdateWorkspaceMeta(ws);
        PreferencesChanged?.Invoke(ws?.Name, viewMode);
        if (ws != null) _ = RefreshPendingAsync();
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (page == Page.Submitted) Submitted.Refresh();
        else _ = RefreshPendingAsync();
    }

    private void OnDiscoverWorkspacesClick(object? sender, RoutedEventArgs e) => _ = DiscoverWorkspacesAndRefreshAsync();

    private void OnFilterChanged(object? sender, TextChangedEventArgs e)
    {
        // TextChanged may be posted after an explicit navigation already applied this filter.
        if (shelfReadingNumber == ReadingAllShelves && string.IsNullOrWhiteSpace(FilterInput.Text)) CancelShelfRead();
        ClearPendingFilter.IsVisible = !string.IsNullOrEmpty(FilterInput.Text);
        if (FilterInput.Text != appliedFilter) RebuildTree(retain: false);
    }

    private Action<bool, bool, bool>? updateTreeTools;

    internal void AttachTreeTools(Control tools, Action<bool, bool, bool> update)
    {
        TreeToolHost.Content = tools;
        updateTreeTools = update;
        UpdateTreeTools();
    }

    internal void ToggleFileLayout() =>
        SetViewMode(viewMode == PendingViewMode.Tree ? PendingViewMode.List : PendingViewMode.Tree, notify: true);

    private void UpdateTreeTools()
    {
        // Expanding all never fetches an unread shelf. It must not keep the toggle in expand mode.
        var collapsed = visibleRows.Any(n => n.CanExpand && !n.IsExpanded &&
            !(n.IsShelf && n.Changelist?.ShelfFiles == null));
        updateTreeTools?.Invoke(viewMode == PendingViewMode.Tree, collapsed, visibleRows.Any(n => n.CanExpand));
    }

    internal void SetAllExpanded(bool expanded)
    {
        if (RememberExpansion) SavePreferences(preferences with { Expanded = expanded, Overrides = null });
        foreach (var root in roots) root.SetExpandedRecursive(expanded);
        RefreshExpandedRows();
    }

    private void RefreshExpandedRows()
    {
        // Never promote a hidden file to a directory or a whole pending CL.
        var selected = SelectedNodes.ToHashSet();
        RefreshVisibleRows(keepViewport: true);
        if (selected.Count > 0)
            P4ListMenu.RestoreSelection<PendingTreeNode>(PendingTree, selected.Contains);
    }

    private void ToggleRow(PendingTreeNode node)
    {
        if (node.Kind == PendingNodeKind.Shelf && node.Changelist is { ShelfFiles: null })
            _ = LoadShelfAsync(node);
        else if (node.PageOwner is { } owner)
            RefreshVisibleRows(owner.LoadNextPage() ?? owner, keepViewport: true);
        else if (node.CanExpand)
        {
            node.IsExpanded = !node.IsExpanded;
            if (RememberExpansion)
            {
                var overrides = preferences.Overrides ?? new Dictionary<string, bool>();
                overrides[ExpansionKey(node)] = node.IsExpanded;
                SavePreferences(preferences with { Overrides = overrides });
                RestoreExpansion(node);
            }
            RefreshExpandedRows();
        }
    }

    private void OnRowToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PendingTreeNode node })
        {
            ToggleRow(node);
            e.Handled = true;
        }
    }

    private bool CanSelectPendingRows => page == Page.Pending &&
        GetEditWorkspaceForCreate() != null && FilterInput.Text == appliedFilter;

    private int RangeAnchor(int fallback)
    {
        var anchor = PendingTree.Selection.AnchorIndex;
        if (anchor >= 0 && anchor < visibleRows.Count && PendingTree.Selection.IsSelected(anchor)) return anchor;
        return PendingTree.SelectedIndex >= 0 ? PendingTree.SelectedIndex : fallback;
    }

    private static bool InFileScope(PendingTreeNode row, int? shelf) =>
        row.File is { } file && (shelf.HasValue ? file.IsShelved && row.ChangeNumber == shelf.Value : !file.IsShelved);

    private void SelectPendingRange(int anchor, int target, bool additive)
    {
        int? shelf = visibleRows[anchor].InShelf ? visibleRows[anchor].ChangeNumber : null;
        if (visibleRows[target].IsFile && !InFileScope(visibleRows[target], shelf))
        {
            SummaryText.Text = Tr("pending.selectOpenedOrShelf");
            return;
        }
        // Select the actual rows, not just a filtered list of command arguments.
        // Ctrl-click still explicitly selects a folder and all its matching files.
        P4ListMenu.SelectRows<PendingTreeNode>(PendingTree, row => InFileScope(row, shelf),
            Math.Min(anchor, target), Math.Max(anchor, target), additive, anchor);
        PendingTree.ScrollIntoView(target);
        PendingTree.ContainerFromIndex(target)?.Focus();
    }

    private void OnPendingRangePointer(object? sender, PointerEventArgs e)
    {
        if (e.Handled || e.KeyModifiers is not (KeyModifiers.Shift or P4ListMenu.CtrlShift) ||
            e.Properties.PointerUpdateKind is not (PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased) ||
            e.Source is not Visual visual || visual.FindAncestorOfType<Button>(includeSelf: true) != null ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } item ||
            !ItemSelectionEventTriggers.ShouldTriggerSelection(item, e)) return;
        e.Handled = true;
        var target = PendingTree.IndexFromContainer(item);
        if (CanSelectPendingRows && target >= 0)
            SelectPendingRange(RangeAnchor(target), target, e.KeyModifiers == P4ListMenu.CtrlShift);
    }

    private void SelectPendingKeyRange(KeyEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var current = item != null ? PendingTree.IndexFromContainer(item) : PendingTree.SelectedIndex;
        if (!CanSelectPendingRows || current < 0) return;
        var anchor = RangeAnchor(current);
        var target = current;
        if (e.Key is not (Key.Enter or Key.Space))
        {
            int? shelf = visibleRows[anchor].InShelf ? visibleRows[anchor].ChangeNumber : null;
            var step = e.Key is Key.Home or Key.Down or Key.PageDown ? 1 : -1;
            var start = e.Key switch { Key.Home => 0, Key.End => visibleRows.Count - 1, _ => current + step };
            var remaining = e.Key is Key.PageUp or Key.PageDown
                ? Math.Max(1, PendingTree.GetRealizedContainers().Count() - 1) : 1;
            target = -1;
            for (var i = start; i >= 0 && i < visibleRows.Count; i += step)
            {
                if (!InFileScope(visibleRows[i], shelf)) continue;
                target = i;
                if (--remaining == 0) break;
            }
            if (target < 0) return;
        }
        SelectPendingRange(anchor, target, e.KeyModifiers == P4ListMenu.CtrlShift);
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) != null) return;
        if (e.KeyModifiers is KeyModifiers.Shift or P4ListMenu.CtrlShift &&
            e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Enter or Key.Space)
        {
            e.Handled = true;
            SelectPendingKeyRange(e);
            return;
        }
        if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            // The ListBox also contains CLs, folders and page controls. Selecting those
            // would include collapsed files or invalidate the whole file selection.
            e.Handled = true;
            if (!CanSelectPendingRows) return;
            var focused = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext
                as PendingTreeNode ?? PendingTree.SelectedItem as PendingTreeNode;
            var shelf = focused?.InShelf == true ? focused.ChangeNumber : (int?)null;
            P4ListMenu.RestoreSelection<PendingTreeNode>(PendingTree, row => InFileScope(row, shelf));
            return;
        }
        if (PendingTree.SelectedItems?.Count != 1) return;
        if (e.KeyModifiers != KeyModifiers.None || PendingTree.SelectedItem is not PendingTreeNode selected) return;
        if (e.Key is Key.Enter or Key.Space && (selected.CanExpand || selected.IsMore))
        {
            ToggleRow(selected);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && selected.IsFile)
            e.Handled = OpenReview(selected);
        else if (e.Key == Key.Left)
        {
            if (selected.CanExpand && selected.IsExpanded) ToggleRow(selected);
            else if (selected.Parent is { } parent) SelectAndReveal(parent);
            else return;
            e.Handled = true;
        }
        else if (e.Key == Key.Right && selected.CanExpand)
        {
            if (!selected.IsExpanded) ToggleRow(selected);
            else if (selected.GetVisibleChildren().FirstOrDefault() is { } child) SelectAndReveal(child);
            e.Handled = true;
        }
    }

    private void SelectAndReveal(PendingTreeNode row)
    {
        var index = visibleRows.IndexOf(row);
        if (index < 0) return;
        PendingTree.SelectedItem = row;
        PendingTree.ScrollIntoView(index);
        if (PendingTree.ContainerFromIndex(index) is { } container) container.Focus();
    }

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual visual ||
            visual.FindAncestorOfType<Button>(includeSelf: true) != null ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not PendingTreeNode node)
            return;
        if (node.CanExpand || node.IsMore)
        {
            e.Handled = true;
            ToggleRow(node);
        }
        else if (node.IsFile)
        {
            e.Handled = true;
            OpenReview(node);
        }
    }


    /// <summary>当前工作区可编辑（新建 CL、改描述、挪文件都用它）。</summary>
    private P4WorkspaceRecord? GetEditWorkspace(PendingTreeNode node)
    {
        if (disposed || loadCts != null || node.Kind != PendingNodeKind.Changelist ||
            currentSnapshot is not { } snapshot || !ReferenceEquals(snapshot.Workspace, SelectedWorkspace))
            return null;
        return snapshot.Workspace;
    }

    private P4WorkspaceRecord? GetEditWorkspaceForCreate() =>
        disposed || loadCts != null || openingSubmit || LocalFiles.Busy ? null :
        currentSnapshot is { } snapshot && ReferenceEquals(snapshot.Workspace, SelectedWorkspace)
            ? snapshot.Workspace : null;

    // ---- Multi-select ----

    /// <summary>当前选中的所有节点（多选时是集合，单选时是那一个）。</summary>
    private IReadOnlyList<PendingTreeNode> SelectedNodes =>
        PendingTree.SelectedItems?.OfType<PendingTreeNode>().ToArray() ?? [];

    // ---- Submit ----

    private async Task ReviewSubmitAsync(P4WorkspaceRecord workspace, PendingFileItem[] pending,
        bool includeOtherFiles = true, int registered = 0)
    {
        if (openingSubmit || LocalFiles.Busy || disposed || workspace != SelectedWorkspace ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        openingSubmit = true;
        SetWorkspaceBusy(true);
        var refresh = false;
        var showError = false;
        void Report(string message, bool error = false)
        {
            if (disposed || workspace != SelectedWorkspace) return;
            showError = error;
            SummaryText.Text = message;
            if (localMode) LocalFiles.SetMessage(message, error);
        }
        Report(Tr("pending.checkingPendingFiles"));
        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            operation.CancelAfter(TimeSpan.FromMinutes(15));
            var token = operation.Token;
            var files = await P4ChangelistSource.PendingSelectionAsync(workspace, pending, token);
            var review = await P4SubmitReview.ChooseAsync(owner, workspace, pendingService, peekSource, files,
                includeOtherFiles, LocalFiles.Drafts, () => refresh = true, token);
            if (review == null || disposed || workspace != SelectedWorkspace)
            {
                Report(refresh ? Tr("pending.submitCancelledKept") :
                    registered > 0 ? Tr("pending.submitCancelledRegistered", registered) : Tr("pending.cancelledUnchanged"));
                return;
            }
            refresh = true;
            Report(review.SaveOnly ? Tr("pending.savingAndChecking") : Tr("pending.checkingAndOpeningP4V"));
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppDomain.CurrentDomain.FriendlyName);
            ClearSubmitNotice();
            Report(await review.ApplyAsync(workspace, pendingService, directory, LocalFiles.Drafts?.Invoke(), token, TrackSubmit));
        }
        catch (Exception error) { Report(error.GetBaseException().Message, true); }
        finally
        {
            openingSubmit = false;
            if (!disposed)
            {
                SetWorkspaceBusy(false);
                if (refresh && workspace == SelectedWorkspace)
                {
                    var message = SummaryText.Text;
                    await RefreshPendingAsync();
                    if (!disposed && workspace == SelectedWorkspace) Report(message ?? "", showError);
                }
            }
        }
    }

    // ---- Create CL / Edit description / Move files ----

    private async void OnNewChangelistClick(object? sender, RoutedEventArgs e) =>
        await CreateChangelistAsync(SelectedPendingFiles());

    private async Task EditDescriptionAsync(PendingTreeNode node, P4WorkspaceRecord workspace)
    {
        if (node.ChangeNumber <= 0) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var text = await PromptTextAsync(owner, Tr("pending.editClDescription"), $"CL {node.ChangeNumber}",
            Tr("pending.descriptionPlaceholder"), node.Changelist?.Description ?? "");
        if (text == null || GetEditWorkspace(node) != workspace) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await P4ChangelistCommands.UpdateDescriptionAsync(workspace, node.ChangeNumber, text, cts.Token);
            if (result.Success) await RefreshAfterEditAsync(workspace);
            if (!disposed && workspace == SelectedWorkspace) SummaryText.Text = result.Message;
        }
        catch (Exception error)
        {
            SummaryText.Text = Tr("pending.updateDescriptionFailed", error.GetBaseException().Message);
        }
    }


    /// <summary>编辑类操作成功后刷新列表。</summary>
    private async Task RefreshAfterEditAsync(P4WorkspaceRecord workspace)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            if (page == Page.Submitted && workspace == SelectedWorkspace)
                Submitted.RefreshWorkspaceVersions();
            var snapshot = await ReadPendingAsync(workspace, cts.Token);
            if (disposed || !ReferenceEquals(workspace, SelectedWorkspace)) return;
            currentSnapshot = snapshot;
            RebuildTree();
            if (SubmitNotice.IsVisible) await UpdateSubmitResultAsync();
            FilesChanged?.Invoke(workspace);
        }
        catch (Exception)
        {
            if (!disposed && workspace == SelectedWorkspace) SummaryText.Text = Tr("pending.doneRefreshFailed");
        }
    }


    /// <summary>单行/多行文本输入；取消返回 null。</summary>
    private static async Task<string?> PromptTextAsync(Window owner, string title, string subtitle, string hint, string initial)
    {
        var input = new TextBox
        {
            Text = initial,
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MinHeight = 120,
            PlaceholderText = hint,
        };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
        };
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = Avalonia.Controls.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Content = new Grid
            {
                Margin = new Avalonia.Thickness(16),
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
                RowSpacing = 10,
            },
        };
        var root = (Grid)dialog.Content!;
        root.Children.Add(new TextBlock { Text = subtitle, FontWeight = Avalonia.Media.FontWeight.SemiBold });
        Grid.SetRow(input, 1);
        root.Children.Add(input);
        var confirmed = false;
        var cancel = new Button { Content = Tr("common.cancel"), MinWidth = 80 };
        cancel.Click += (_, _) => dialog.Close();
        var ok = new Button { Content = Tr("pending.ok"), MinWidth = 80 };
        void Save()
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            confirmed = true;
            dialog.Close();
        }
        ok.Click += (_, _) => Save();
        input.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        dialog.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); }
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; Save(); }
        }, RoutingStrategies.Tunnel);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        dialog.Opened += (_, _) => input.Focus();
        await dialog.ShowDialog(owner);
        return confirmed ? input.Text ?? "" : null;
    }


    private void SetLoading(bool loading, string? status = null)
    {
        LoadingBar.IsVisible = loading;
        if (page == Page.Pending) FollowSelection();
        RefreshButton.IsEnabled = !loading && !LocalFiles.Busy && !openingSubmit;
        UpdateSubmitButton();
        if (!string.IsNullOrWhiteSpace(status)) SummaryText.Text = status;
    }

    private void ShowOverlay(string title, string detail)
    {
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        StatusOverlay.IsVisible = true;
    }

    internal void ShowOpenDiffError(Exception error)
    {
        if (!disposed) ShowOverlay(Tr("pending.openPendingDiffFailed"), error.GetBaseException().Message);
    }

    private void HideOverlay() => StatusOverlay.IsVisible = false;

    private void CancelPendingLoad()
    {
        var previous = loadCts;
        loadCts = null;
        previous?.Cancel();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        EndTreeDrag();
        lifetime.Cancel();
        lifetime.Dispose();
        ClearSubmitNotice();
        SummaryCards.ItemsSource = null;
        FileSummary.Reset();
        LocalFiles.Dispose();
        Submitted.Dispose();
        CancelPendingLoad();
        ClosePreview();
        CancelShelfRead();
        peekSource.Dispose();
        OpenChangelistRequested = null;
        PreferencesChanged = null;
    }
}
