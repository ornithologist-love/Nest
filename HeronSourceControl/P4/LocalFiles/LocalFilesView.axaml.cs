using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

internal sealed record LocalChangeChoice(int Number, string Label)
{
    public override string ToString() => Label;
}

internal sealed record LocalFileRow(P4LocalFile File, string Name, bool StatusKnown)
{
    public Bitmap Icon => File.IsFolder ? P4VIcons.DepotFolderIcon : P4VIcons.ForAction(File.Action, false, false);
    public string Change => !File.Open ? "" : File.Change == 0 ? "default" : File.Change.ToString();
    public string Occupied => File.Locked ? Tr("files.occupied.exclusive", File.Others) : File.OurLock ? Tr("files.occupied.ourLock", File.Others) :
        File.SubmitLock.Length > 0 ? Tr("files.occupied.submitLock", File.SubmitLock) : File.Others.Length != 0 ? File.Others :
        File.Exclusive ? File.Open ? Tr("files.occupied.iExclusive") : Tr("common.exclusiveCheckout") : "";
    public bool Alert => File.LocalEdit || File.Unresolved;
    public string Versions => File.Head > 0 ? $"{(File.Have > 0 ? $"#{File.Have}" : "—")} / #{File.Head}" : "";
    public bool Synced => StatusKnown && !File.IsFolder && File.Have > 0 && !File.NeedsSync && !File.Open &&
        !File.LocalEdit && !File.ContentUnchecked;
    public string State => File switch
    {
        { IsFolder: true } => File.Exists ? Tr("files.state.folder") : Tr("files.state.unsyncedFolder"),
        _ when !StatusKnown => Tr("files.state.unknown"),
        { Unresolved: true } => Tr("files.unresolved"),
        _ when P4ChangelistSource.IsStructuralConflict(File) => Tr("files.state.pathConflict"),
        { CanMergeLatest: true } => Tr("files.state.needSync"),
        { Action: "move/add" } => Tr("files.state.renameNew"),
        { Action: "move/delete" } => Tr("files.state.renameOld"),
        { Action: "integrate" } => Tr("files.state.integrate"),
        { Action: "add" } => Tr("files.state.pendingAdd"),
        { Action: "delete" } => Tr("common.markedForDelete"),
        { Action: "edit" } => File.Exists ? Tr("common.checkedOut") : Tr("files.state.checkedOutMissing"),
        { Open: true } => File.Action,
        { LocalEdit: true } => Tr("files.state.localEdit"),
        { Missing: true } => Tr("common.localMissing"),
        { Deleted: true } => File.Have > 0 ? Tr("files.state.depotDeleted") : Tr("files.filter.localOnly"),
        { Depot.Length: 0 } => Tr("files.filter.localOnly"),
        { Have: 0 } => File.Exists ? Tr("files.state.sameNameLocal") : Tr("files.state.notRetrieved"),
        { NeedsSync: true } => Tr("files.state.behind", File.Head - File.Have),
        { ContentUnchecked: true } => Tr("files.state.unchecked"),
        { ReadOnlyMapping: true } => Tr("files.state.readOnly"),
        _ => Tr("common.synced"),
    };
    public string Description => $"{File.Path}\n{State}  {Versions}  {Occupied}  {Change}  {File.FileType}\n{File.Depot}\n{File.Others}".Trim();
}

public sealed partial class LocalFilesView : UserControl, IDisposable
{
    P4WorkspaceRecord? workspace;
    P4LocalListing? listing;
    string folder = "", query = "";
    CancellationTokenSource? reading, operation;
    bool disposed, updating;
    const int PageSize = 96;
    int tilePage;
    long selectionRevision;
    ListBox CurrentList => Tiles.IsVisible ? Tiles : Files;
    internal bool Busy => operation != null;
    internal event Action<bool>? BusyChanged;
    internal event Action<string?>? SyncStatus;
    internal void CancelSync() => operation?.Cancel();
    internal Func<P4WorkspaceRecord, HashSet<string>, bool>? ApplyRevertedEdits { get; set; }
    internal Func<Task>? Edited { get; set; }
    internal event Action<P4LocalFile, bool>? PreviewRequested;
    internal event Action<PendingFileItem[], bool, int>? SubmitRequested;
    internal event Action<string, int?>? SubmittedRequested;
    internal event Action<string>? PendingRequested;
    internal event Action<string, HistoryStart, P4AssetRevision?>? HistoryRequested;
    internal Func<IEnumerable<string>>? Drafts { get; set; }

    public LocalFilesView()
    {
        InitializeComponent();
        InitializeBookmarks();
        Filter.SelectionChanged += (_, _) =>
        {
            tilePage = 0;
            if (Filter.SelectedIndex == 5 && listing?.Rows.Any(f => f.ContentUnchecked) == true)
                _ = RefreshAsync();
            else ApplyFilter();
        };
        foreach (var list in new[] { Files, Tiles })
        {
            P4ListMenu.Attach(list, BuildLocalMenu);
            list.SelectionChanged += (_, _) =>
            {
                if (ReferenceEquals(list, CurrentList)) selectionRevision++;
                UpdateCommands();
            };
        }
        Search.TextChanged += (_, _) =>
        {
            if (updating) return;
            if (query.Length > 0 && string.IsNullOrWhiteSpace(Search.Text)) _ = NavigateAsync(folder);
            SearchButton.Content = query.Length > 0 && query == Search.Text?.Trim() ? Tr("common.clear") : Tr("files.search");
        };
        SetChangelists(null);
        UpdateCommands();
    }

    int? targetAfterRefresh;

    internal void SetChangelists(PendingSnapshot? snapshot, int? select = null)
    {
        var number = select ?? targetAfterRefresh ?? TargetNumber;
        targetAfterRefresh = null;
        var choices = new List<LocalChangeChoice> { new(0, "default") };
        if (snapshot != null && snapshot.Workspace == workspace)
            choices.AddRange(snapshot.Changelists.Where(c => !c.IsDefault).Select(c =>
                new LocalChangeChoice(c.Number, $"CL {c.Number}  {c.SingleLineDescription}")));
        Target.ItemsSource = choices;
        Target.SelectedItem = choices.FirstOrDefault(c => c.Number == number) ?? choices[0];
    }

    internal void Bind(P4WorkspaceRecord? next)
    {
        if (workspace == next || disposed) return;
        reading?.Cancel();
        workspace = next;
        listing = null;
        folder = next == null ? "" : Path.TrimEndingDirectorySeparator(next.Root);
        ResetTree();
        if (next != null && Path.IsPathFullyQualified(folder))
            _ = ToggleBranchAsync(new WorkspaceFolderRow(folder, next.Name, 0, "▸"));
        query = "";
        Location.Text = ".";
        Search.Text = "";
        Filter.SelectedIndex = 0;
        tilePage = 0;
        CurrentList.ItemsSource = null;
        Message.Text = "";
        SetChangelists(null);
        UpdateCommands();
    }

    internal Task RefreshAsync() => Busy ? Task.CompletedTask : NavigateAsync(folder, query);
    internal bool ListHasFocus => CurrentList.IsKeyboardFocusWithin;
    internal void FocusList() => P4ListMenu.FocusSelection(CurrentList);

    internal async Task LocateAsync(string path)
    {
        await NavigateAsync(Path.GetDirectoryName(path)!, focus: path);
        if (!IsEffectivelyVisible || disposed || reading != null) return;
        if (listing is { Warning: null } && CurrentList.SelectedItem == null)
            SetMessage(Tr("files.locate.missing"), true);
        FocusList();
    }

    async Task NavigateAsync(string destination, string search = "", string? focus = null, int? restoreFilter = null,
        P4WorkspaceLocation? address = null)
    {
        if (disposed || workspace is not { } ws) return;
        destination = Path.TrimEndingDirectorySeparator(destination);
        reading?.Cancel();
        using var request = new CancellationTokenSource();
        reading = request;
        var same = P4ChangelistSource.LocalPaths.Equals(folder, destination) && query == search;
        if (!same)
        {
            if (!restoreFilter.HasValue) RememberLocation();
            listing = null;
            tilePage = 0;
            CurrentList.ItemsSource = null;
            Filter.SelectedIndex = restoreFilter ?? 0;
        }
        else if (focus != null && !restoreFilter.HasValue) Filter.SelectedIndex = 0;
        folder = destination;
        query = search;
        Location.Text = Path.GetRelativePath(ws.Root, folder);
        Location.CaretIndex = Location.Text.Length;
        ToolTip.SetTip(Location, Tr("files.nav.pathTipFull", folder));
        updating = true;
        Search.Text = search;
        updating = false;
        SearchButton.Content = query.Length > 0 ? Tr("common.clear") : Tr("files.search");
        SetMessage(search.Length > 0 ? Tr("files.search.working") : Tr("files.list.reading"));
        UpdateCommands();
        var initialSelectionRevision = selectionRevision;
        try
        {
            var checkWritable = Filter.SelectedIndex == 5;
            if (checkWritable) SetMessage(Tr("files.delete.checkingLocal"));
            var result = await P4ChangelistSource.ReadLocalFilesAsync(ws, folder, search, request.Token, checkWritable);
            if (request.IsCancellationRequested || disposed || workspace != ws) return;
            if (selectionRevision != initialSelectionRevision)
            {
                focus = null;
                address = null;
            }
            if (!checkWritable && Filter.SelectedIndex == 5 && result.Rows.Any(f => f.ContentUnchecked))
            {
                await NavigateAsync(folder, search, focus);
                return;
            }
            var refocus = same && ListHasFocus;
            // The old rows are still selectable during a refresh. Capture the live selection
            // before rebinding instead of bringing back the paths selected when the read started.
            var selected = same && focus == null ? Selected().Select(f => f.Path).ToHashSet(P4ChangelistSource.LocalPaths) : null;
            listing = result;
            DisplayDirectory(ws, result, same);
            ApplyFilter(focus);
            if (focus != null || selected is { Count: > 0 })
            {
                P4ListMenu.RestoreSelection<LocalFileRow>(CurrentList, item => focus != null
                    ? P4ChangelistSource.LocalPaths.Equals(item.File.Path, focus) : selected!.Contains(item.File.Path));
                if (CurrentList.SelectedItem != null) CurrentList.ScrollIntoView(CurrentList.SelectedItem);
            }
            if (refocus && CurrentList.IsEffectivelyEnabled) FocusList();
            if (result.Warning != null) SetMessage(Tr("files.list.p4UnavailableWarn", result.Warning), true);
            else if (result.Rows.Any(f => f.ContentUnchecked)) SetMessage(Tr("files.list.manyWritable"));
            else if (result.Truncated) SetMessage(Tr("files.search.truncated"));
            else SetMessage(search.Length == 0 ? Tr("files.list.hint") : Tr("files.search.scope", search));
            if (address != null && IsEffectivelyVisible && Location.IsKeyboardFocusWithin)
            {
                FocusList();
                if (address.Version is { } version)
                    HistoryRequested?.Invoke(version.DepotPath, HistoryStart.List, version);
                else if (focus != null && CurrentList.SelectedItem == null && result.Warning == null)
                    SetMessage(Tr("files.locate.stateChanged"), true);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (reading == request) SetMessage(Tr("files.list.canceled"));
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested || disposed) return;
            listing = null;
            CurrentList.ItemsSource = null;
            SetMessage(error.GetBaseException().Message, true);
        }
        finally
        {
            if (reading == request)
            {
                reading = null;
                if (!disposed) UpdateCommands();
            }
        }
    }

    void OnToggleThumbnails(object? sender, RoutedEventArgs e)
    {
        if (listing == null || Busy || reading != null) return;
        var paths = Selected().Select(f => f.Path).ToHashSet(P4ChangelistSource.LocalPaths);
        var show = Files.IsVisible;
        CurrentList.ItemsSource = null;
        Files.IsVisible = FileHeader.IsVisible = !show;
        Tiles.IsVisible = GridHeader.IsVisible = show;
        ViewButton.Content = show ? Tr("common.list") : Tr("files.view.thumbnails");
        tilePage = 0;
        ApplyFilter(paths.FirstOrDefault());
        P4ListMenu.RestoreSelection<LocalFileRow>(CurrentList, item => paths.Contains(item.File.Path));
        if (CurrentList.SelectedItem != null) CurrentList.ScrollIntoView(CurrentList.SelectedItem);
        FocusList();
    }

    void OnPage(object? sender, RoutedEventArgs e)
    {
        if (Busy || reading != null) return;
        tilePage += sender == NextPage ? 1 : -1;
        ApplyFilter();
        if (Tiles.ItemCount > 0) Tiles.ScrollIntoView(0);
    }

    void ApplyFilter(string? focus = null)
    {
        if (listing == null || disposed) return;
        bool Match(P4LocalFile f) => Filter.SelectedIndex switch
        {
            1 => f.NeedsSync,
            2 => f.Open,
            3 => f.Others.Length != 0 || f.Locked,
            4 => f.CanAdd,
            5 => f.LocalEdit,
            6 => f.Unresolved,
            _ => true,
        };
        // Avalonia preserves equal records on ItemsSource replacement. Restore
        // the selection once by path, including files whose status changed.
        var rows = listing.Rows.Where(Match);
        if (Tiles.IsVisible)
        {
            var matches = rows.ToArray();
            if (focus != null) tilePage = Math.Max(0, Array.FindIndex(matches, r => P4ChangelistSource.LocalPaths.Equals(focus, r.Path))) / PageSize;
            var pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
            tilePage = Math.Clamp(tilePage, 0, pages - 1);
            PageNumber.Text = Tr("files.page.status", matches.Length, tilePage + 1, pages);
            PreviousPage.IsEnabled = tilePage > 0;
            NextPage.IsEnabled = tilePage + 1 < pages;
            rows = matches.Skip(tilePage * PageSize).Take(PageSize);
        }
        CurrentList.SelectedItems?.Clear();
        CurrentList.ItemsSource = rows.Select(f => new LocalFileRow(f,
            query.Length > 0 ? Path.GetRelativePath(folder, f.Path) : Path.GetFileName(f.Path), listing.Warning == null)).ToArray();
        UpdateCommands();
    }

    P4LocalFile[] Selected() => CurrentList.SelectedItems?.OfType<LocalFileRow>().Select(r => r.File)
        .DistinctBy(f => f.Path, P4ChangelistSource.LocalPaths).ToArray() ?? [];
    int TargetNumber => (Target.SelectedItem as LocalChangeChoice)?.Number ?? 0;

    void UpdateCommands()
    {
        var selected = Selected();
        var any = selected.Length > 0;
        var single = selected.Length == 1 ? selected[0] : null;
        var ready = !Busy && reading == null && workspace != null && listing is { Warning: null };
        Progress.IsVisible = Cancel.IsVisible = Busy || reading != null;
        Commands.IsEnabled = Target.IsEnabled = ready;
        Navigation.IsEnabled = CurrentList.IsEnabled = GridHeader.IsEnabled = !Busy;
        if (Folders != null) Folders.IsEnabled = !Busy;
        BackButton.IsEnabled = backwards.Count != 0;
        ForwardButton.IsEnabled = forwards.Count != 0;
        RootButton.IsEnabled = UpButton.IsEnabled = workspace != null &&
            (!P4ChangelistSource.LocalPaths.Equals(Path.TrimEndingDirectorySeparator(workspace.Root), folder) || query.Length > 0);
        SyncButton.Content = any ? Tr("files.sync.selected", selected.Length) : Tr("files.sync.folder");
        SyncButton.IsEnabled = ready && (any ? selected.All(f => f.CanSync) : query.Length == 0 && Filter.SelectedIndex == 0);
        CheckoutButton.IsEnabled = ready && any && selected.All(f => f.IsFolder || f.CanEdit);
        OccupancyButton.IsVisible = single is { Depot.Length: > 0 } && (single.Others.Length > 0 || single.OurLock || single.Locked);
        AddButton.IsEnabled = ready && any && selected.All(f => f.CanAdd);
        ReconcileButton.IsEnabled = ready && (any || query.Length == 0 && Filter.SelectedIndex == 0);
        RepairButton.IsVisible = any ? selected.All(f => f.IsFolder || f.Missing) : query.Length == 0 && Filter.SelectedIndex == 0;
        RepairButton.IsEnabled = ready && RepairButton.IsVisible;
        RevertButton.IsEnabled = ready && any && selected.All(f => f.IsFolder || f.CanRevert);
        HistoryButton.IsEnabled = ready && (single is { Head: > 0, Depot.Length: > 0 } or { IsFolder: true } ||
            !any && query.Length == 0);
        HistoryButton.Content = single?.IsFolder != false ? Tr("common.folderHistory") : Tr("files.history.button");
        CompareButton.IsEnabled = ready && single is { CanCompare: true };
        var unresolved = selected.Count(f => f.Open && f.Unresolved);
        ResolveButton.IsEnabled = ready && unresolved > 0;
        ResolveButton.IsVisible = unresolved > 0;
        ResolveButton.Content = unresolved > 1 ? Tr("files.resolve.each", unresolved) : Tr("common.resolveEllipsis");
        SubmitButton.IsEnabled = ready && any && selected.All(f =>
            f.IsFolder || f.Open || f.CanAdd || f.LocalEdit || f.Missing || f.ContentUnchecked && f.CanEdit);
        SubmitButton.Content = selected.Any(f => f.IsFolder) ? Tr("files.folder.submit") :
            any && selected.Any(f => !f.Open) && SubmitButton.IsEnabled ? Tr("files.submit.register") : Tr("common.submitSelected");
        Count.Text = any ? Tr("files.selectedCount", selected.Length, CurrentList.ItemCount) : Tr("common.itemCount", CurrentList.ItemCount);
        Empty.IsVisible = CurrentList.ItemCount == 0 && reading == null && listing != null;
        Empty.Text = query.Length == 0 && Filter.SelectedIndex == 0 ? Tr("files.empty.folder") : Tr("files.empty.noMatch");
    }

    internal void SetMessage(string message, bool error = false)
    {
        Message.Text = message;
        Message.Classes.Set("blocked", error);
    }

    void OnCancel(object? sender, RoutedEventArgs e)
    {
        operation?.Cancel();
        reading?.Cancel();
    }

    void OnRoot(object? sender, RoutedEventArgs e)
    {
        if (workspace != null) _ = NavigateAsync(workspace.Root);
    }

    void OnUp(object? sender, RoutedEventArgs e)
    {
        if (query.Length > 0) _ = NavigateAsync(folder);
        else if (UpButton.IsEnabled && Path.GetDirectoryName(folder) is { } parent)
            _ = NavigateAsync(parent, focus: folder);
    }

    void OnLocationKey(object? sender, KeyEventArgs e)
    {
        if (workspace is not { } ws || Busy || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            reading?.Cancel();
            Location.Text = Path.GetRelativePath(ws.Root, folder);
            FocusList();
            return;
        }
        _ = OpenAddressAsync(ws, Location.Text ?? "");
    }

    async Task OpenAddressAsync(P4WorkspaceRecord ws, string text)
    {
        reading?.Cancel();
        using var request = new CancellationTokenSource();
        reading = request;
        SetMessage(Tr("files.locate.working"));
        UpdateCommands();
        try
        {
            var address = await P4ChangelistSource.ResolveWorkspaceLocationAsync(ws, text, request.Token);
            if (disposed || request.IsCancellationRequested || workspace != ws || !IsEffectivelyVisible) return;
            if (Location.Text != text) { SetMessage(Tr("files.locate.edited")); return; }
            reading = null;
            await NavigateAsync(address.Folder, focus: address.File, address: address);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed && !request.IsCancellationRequested) SetMessage(error.GetBaseException().Message, true);
        }
        finally
        {
            if (reading == request)
            {
                reading = null;
                if (!disposed)
                {
                    if (request.IsCancellationRequested) SetMessage(Tr("files.locate.canceled"));
                    UpdateCommands();
                }
            }
        }
    }

    void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        _ = NavigateAsync(folder, e.Key == Key.Enter ? Search.Text?.Trim() ?? "" : "");
    }

    void OnSearch(object? sender, RoutedEventArgs e)
    {
        var phrase = Search.Text?.Trim() ?? "";
        _ = NavigateAsync(folder, phrase == query ? "" : phrase);
    }

    void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) == null) return;
        OpenSelected();
    }

    void OpenSelected()
    {
        if (Selected() is not [var file]) return;
        if (file.IsFolder) _ = NavigateAsync(file.Path);
        else if (HistoryButton.IsEnabled) PreviewRequested?.Invoke(file, true);
        else if (CompareButton.IsEnabled) PreviewRequested?.Invoke(file, false);
    }

    void OnHistory(object? sender, RoutedEventArgs e)
    {
        if (!HistoryButton.IsEnabled) return;
        if (Selected() is not [var file]) SubmittedRequested?.Invoke(folder, null);
        else if (file.IsFolder) SubmittedRequested?.Invoke(file.Path, null);
        else PreviewRequested?.Invoke(file, true);
    }

    async void OnOccupancy(object? sender, RoutedEventArgs e)
    {
        if (Selected() is not [{ Depot.Length: > 0 } file] || workspace is not { } ws) return;
        var open = await P4CheckoutDialog.ShowAsync(this, ws.Root, ws.ToConnection(), file.Depot,
            allowCheckout: file.CanRequestCheckout);
        if (disposed || workspace != ws) return;
        await RefreshAsync();
        if (!open || disposed || workspace != ws || Busy) return;
        var current = listing?.Rows.FirstOrDefault(f => f.Depot == file.Depot && P4ChangelistSource.LocalPaths.Equals(f.Path, file.Path));
        if (listing?.Warning == null && current is { CanEdit: true })
            OpenFiles(false, [current], chooseTarget: true);
        else SetMessage(Tr("files.occupancy.changed"), true);
    }

    void OnCompare(object? sender, RoutedEventArgs e)
    {
        if (CompareButton.IsEnabled && Selected() is [var file]) PreviewRequested?.Invoke(file, false);
    }

    void OnSubmit(object? sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (SubmitButton.IsEnabled && selected.Length > 0)
            SubmitLocal(selected);
    }

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (Busy) return false;
        if (BookmarkShortcut(e)) return true;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.F or Key.L)
        {
            var control = e.Key == Key.F ? Search : Location;
            control.Focus();
            control.SelectAll();
            return true;
        }
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Left or Key.Right)
        {
            OnTravel(e.Key == Key.Left ? BackButton : ForwardButton, e);
            return true;
        }
        if (!CurrentList.IsKeyboardFocusWithin) return false;
        switch (e.KeyModifiers, e.Key)
        {
            case (KeyModifiers.None, Key.Enter): OpenSelected(); break;
            case (KeyModifiers.None, Key.Back):
            case (KeyModifiers.Alt, Key.Up): OnUp(null, e); break;
            case (P4ListMenu.CtrlShift, Key.G) when SyncButton.IsEnabled: OnSync(null, e); break;
            case (KeyModifiers.Control, Key.T) when CurrentList.SelectedIndex < 0: OnHistory(null, e); break;
            case (KeyModifiers.Control, Key.Enter): OnSubmit(null, e); break;
            default: return false;
        }
        return true;
    }

    void BuildLocalMenu(P4ListMenu menu)
    {
        var selected = Selected();
        if (selected.Length == 0 || Busy || !Commands.IsEnabled) return;
        var one = selected.Length == 1 ? selected[0] : null;
        if (one?.IsFolder == true) menu.Add(Tr("files.folder.enter"), OpenSelected, Key.Enter, KeyModifiers.None);
        menu.Add(Tr("common.syncEllipsis"), () => OnSync(null, new()), Key.G, P4ListMenu.CtrlShift, SyncButton.IsEnabled);
        if (one != null && (one.IsFolder || one.Head > 0))
            menu.Add(Tr("files.revision.menu"), () => _ = ChooseRevisionAsync(one), enabled: !one.Open);
        menu.Add(Tr("files.checkout"), () => OnCheckout(null, new()), Key.E, enabled: CheckoutButton.IsEnabled);
        if (one is { CanEdit: true }) menu.Add(Tr("files.checkout.toChange"), () => OpenFiles(false, chooseTarget: true));
        if (one is { Depot.Length: > 0 }) menu.Add(Tr("common.viewLocks"), () => OnOccupancy(null, new()));
        if (AddButton.IsEnabled) menu.Add(Tr("files.add.toPending"), () => OnAdd(null, new()));
        if (one is { IsFolder: false, Have: > 0 } && one.Action is "" or "edit")
            menu.Add(Tr("common.renameMove"), () => _ = RenameAsync(one), Key.F2, KeyModifiers.None, one.CanRename);
        if (selected.All(f => !f.IsFolder && f.Have > 0 && !f.Open))
            menu.Add(Tr("files.delete.menu"), () => MarkDelete(selected), Key.Delete, KeyModifiers.None, selected.All(f => f.CanMarkDelete));
        menu.Add(Tr("files.reconcile.menu"), () => OnReconcile(null, new()), enabled: ReconcileButton.IsEnabled);
        if (RepairButton.IsEnabled) menu.Add(Tr("files.repair.menu"), () => RepairMissing(selected));
        if (selected.All(f => f.Open && !f.OurLock && f.SubmitLock.Length == 0))
            menu.Add(Tr("common.lock"), () => SetSubmitLock(true));
        if (selected.All(f => f.Open && f.OurLock)) menu.Add(Tr("common.unlock"), () => SetSubmitLock(false), Key.U);
        if (ResolveButton.IsEnabled) menu.Add(ResolveButton.Content!.ToString()!, () => OnResolve(null, new()));
        if (one is { IsFolder: true }) menu.Add(Tr("files.resolve.folder"), () => ResolveFolder(one));
        if (one != null)
        {
            menu.Group();
            menu.Add(one.IsFolder ? Tr("common.folderHistory") : Tr("files.history.button"), () => OnHistory(null, new()), Key.T, enabled: HistoryButton.IsEnabled);
            if (!one.IsFolder)
                menu.Add(Tr("common.diffLocalHave"), () => OnCompare(null, new()), Key.D, enabled: CompareButton.IsEnabled);
            if (one.Head > 0)
            {
                menu.Add(Tr("common.chooseRevision"), () => HistoryRequested?.Invoke(one.Depot, HistoryStart.Compare, null), Key.D, P4ListMenu.CtrlShift);
                if (P4ChangelistSource.HasPictureHistory(one.Depot))
                    menu.Add(Tr("common.findByImage"), () => HistoryRequested?.Invoke(one.Depot, HistoryStart.Pictures, null));
                menu.Add(P4ListMenu.TimelineLabel(one.Depot), () => HistoryRequested?.Invoke(one.Depot, HistoryStart.Timeline, null),
                    Key.T, P4ListMenu.CtrlShift, one.FileType.Length == 0 || P4ChangelistSource.CanPreview(one.Pending));
                menu.Add(Tr("common.findBeforeRename"), () => HistoryRequested?.Invoke(one.Depot, HistoryStart.PreviousName, null), Key.R, P4ListMenu.CtrlShift);
                menu.Add(Tr("files.undo.menu"), () => _ = ChooseUndoAsync(one), enabled: !one.Open && !one.Deleted);
            }
        }
        menu.Group();
        if (RevertButton.IsEnabled)
        {
            menu.Add(Tr("common.revertUnchanged"), () => _ = RevertAsync(true));
            menu.Add(Tr("files.revert.selected"), () => OnRevert(null, new()), Key.R);
        }
        if (SubmitButton.IsEnabled) menu.Add(SubmitButton.Content!.ToString()!, () => OnSubmit(null, new()), Key.S);
        if (SubmitButton.IsEnabled && selected.Any(f => f.IsFolder))
            menu.Add(Tr("files.submit.checkMissed"), () => SubmitLocal(selected, checkOffline: true));
        menu.Group();
        if (one is { Open: true, Depot.Length: > 0 })
            menu.Add(Tr("common.locatePending"), () => PendingRequested?.Invoke(one.Depot));
        if (one != null) AddBookmarkItem(menu, one.Path);
        if (one != null && query.Length > 0)
            menu.Add(Tr("files.locate.folder"), () => _ = NavigateAsync(Path.GetDirectoryName(one.Path)!, focus: one.Path));
        if (one?.Exists == true) menu.Add(Tr("common.showInExplorer"), () => _ = RevealAsync(one.Path), Key.S, P4ListMenu.CtrlShift);
        menu.Add(Tr("common.copyLocalPath"), () => _ = CopyAsync(string.Join(Environment.NewLine, selected.Select(f => f.Path))), Key.C);
        if (selected.All(f => f.Depot.Length > 0))
            menu.Add(Tr("common.copyDepotPath"), () => _ = CopyAsync(string.Join(Environment.NewLine, selected.Select(f => f.Depot))),
                Key.C, P4ListMenu.CtrlShift);
    }

    async Task CopyAsync(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch (Exception e) { SetMessage(e.Message, true); }
    }

    async Task RevealAsync(string path)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchDirectoryInfoAsync(
                new DirectoryInfo(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!));
        }
        catch (Exception e) { SetMessage(e.Message, true); }
    }

    public void Dispose()
    {
        disposed = true;
        ResetTree();
        reading?.Cancel();
        operation?.Cancel();
    }
}
