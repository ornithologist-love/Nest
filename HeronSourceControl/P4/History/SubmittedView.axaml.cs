using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView : UserControl, IDisposable
{
    P4WorkspaceRecord? workspace, previousWorkspace;
    string directory = "", user = "", words = "", client = "", fileName = "";
    readonly List<P4Submission> items = [];
    int? before;
    int loadedChanges;
    CancellationToken? readingVersions;
    bool showVersions;
    bool ShowingWorkspaceVersions => detail?.Files.FirstOrDefault()?.WorkspaceStamp != null;
    bool OnlyUpdates => UpdatesOnly.IsChecked == true;
    int updateCount;
    P4HistoryRevision[]? selectionBeforeVersions;
    P4SubmissionDetails? detail;
    CancellationTokenSource? request;
    bool updating, filteringFiles, compactActions, emptySearch;
    string appliedFileFilter = "";
    internal LocalFilesView? Local { get; set; }
    internal event Action<P4HistoryRevision, HistoryStart>? PreviewRequested;
    internal event Action? FileSelectionChanged;
    internal event Action? ShowSelectionSummary;
    internal P4HistoryRevision[] SummaryFiles(bool all) => detail == null ? [] :
        all ? ChangedFiles.Items.OfType<P4HistoryRevision>().ToArray() : SelectedFiles();
    internal void FocusFileList() => P4ListMenu.FocusSelection(ChangedFiles);
    internal Action<P4ListMenu, string>? AddFileLocations { get; set; }
    internal event Action<int, string?>? ReviewRequested;

    public SubmittedView()
    {
        InitializeComponent();
        SearchFileName.TextChanged += (_, _) => UpdateButtons();
        Changes.AddHandler(KeyDownEvent, OnListNavigation, RoutingStrategies.Tunnel);
        ChangedFiles.AddHandler(KeyDownEvent, OnListNavigation, RoutingStrategies.Tunnel);
        P4ListMenu.Attach(Changes, BuildChangeMenu);
        P4ListMenu.Attach(ChangedFiles, BuildFileMenu);
        MoreChangeActions.Click += (_, _) => P4ListMenu.OpenSelection(Changes);
        MoreFileActions.Click += (_, _) => P4ListMenu.OpenSelection(ChangedFiles);
        FileArea.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 400 || e.NewSize is { Width: < 505, Height: < 460 };
            if (compactActions == compact) return;
            compactActions = compact;
            DescriptionScroll.MaxHeight = compact ? 42 : 92;
            UpdateButtons();
        };
        P4PairDrag.Attach<P4Submission>(Changes,
            (a, b) => workspace == null || updating || CompareRequested == null || a.Change == b.Change ? null :
                Tr("history.compareClRange", Math.Min(a.Change, b.Change), Math.Max(a.Change, b.Change)),
            (a, b) => CompareChanges([a, b]));
        UpdateButtons();
    }

    internal void Open(P4WorkspaceRecord ws, string folder, int? number = null, bool resume = false, string? depot = null)
    {
        request?.Cancel();
        workspace = ws;
        if (resume && previousWorkspace == ws)
        {
            Refresh();
            return;
        }
        if (previousWorkspace != ws)
        {
            items.Clear();
            before = null;
            returnTo = null;
            direct = false;
            showVersions = false;
            UpdatesOnly.IsChecked = false;
            ClearDetail();
        }
        if (number != null) SaveResults();
        else range = null;
        previousWorkspace = ws;
        directory = WorkspacePath(ws, folder);
        Author.Text = ClientFilter.Text = SearchFileName.Text = Description.Text = FileFilter.Text = "";
        UpdateFilters();
        ChangeNumber.Text = number?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (number != null) _ = ReadNumberAsync(number.Value, depot);
        else _ = SearchAsync(false);
    }

    internal void Reset()
    {
        request?.Cancel();
        request = null;
        workspace = null;
    }

    internal void Refresh()
    {
        if (direct && !string.IsNullOrWhiteSpace(ChangeNumber.Text)) OnNumber(null, new());
        else _ = SearchAsync(false, retain: true);
    }

    internal void FocusList(bool files = false) => P4ListMenu.FocusSelection(
        (files || ChangedFiles.IsKeyboardFocusWithin) && ChangedFiles.ItemCount > 0 ? ChangedFiles : Changes);

    // Enter hands focus to the results only if the user hasn't started another
    // query, moved the caret or switched panes while the server was responding.
    Func<bool> CaptureResultFocus(TextBox? confirmed = null)
    {
        var manager = TopLevel.GetTopLevel(this)?.FocusManager;
        var origin = manager?.GetFocusedElement();
        var input = (confirmed?.Text, confirmed?.SelectionStart, confirmed?.SelectionEnd);
        return () =>
        {
            if (!IsEffectivelyVisible || !IsEffectivelyEnabled) return false;
            if (manager?.GetFocusedElement() is not { } current) return true;
            if (!ReferenceEquals(current, origin)) return false;
            return current is not TextBox field || ReferenceEquals(field, confirmed) &&
                (field.Text, field.SelectionStart, field.SelectionEnd) == input;
        };
    }

    private async Task RunAsync(string message, Func<P4WorkspaceRecord, CancellationToken, Task> action)
    {
        if (workspace is not { } ws) return;
        request?.Cancel();
        using var next = new CancellationTokenSource();
        request = next;
        Result.Text = message;
        UpdateButtons();
        try
        {
            await action(ws, next.Token);
            next.Token.ThrowIfCancellationRequested();
            // Refresh the optional column only after the CL and selection have been restored.
            // A stopped or failed fstat must not hide a successfully described CL.
            if (showVersions && detail is { Files.Count: > 0 } current && !ShowingWorkspaceVersions)
                await ApplyWorkspaceVersionsAsync(ws, current, next.Token);
        }
        catch (OperationCanceledException) when (next.IsCancellationRequested)
        {
            if (request == next) Result.Text = Tr("history.stopped");
        }
        catch (Exception error)
        {
            if (!next.IsCancellationRequested) Result.Text = error.GetBaseException().Message;
        }
        finally
        {
            if (request == next)
            {
                request = null;
                UpdateButtons();
            }
        }
    }

    string FileQuery => FileFilter.Text?.Trim() ?? "";
    string NameQuery => SearchFileName.Text?.Trim() ?? "";
    bool ScopedByName => fileName.Length > 0 || NameQuery.Length > 0;
    bool DetailReady => request == null && workspace != null && detail != null &&
        SelectedChanges() is [var row] && row.Change == detail.Header.Change && FileQuery == appliedFileFilter;
    // A direct right-click can open the CL menu while its detail is loading.
    // The CL selection is already authoritative. Never widen a file filter or a multi-selection.
    bool CanTakeChange => workspace != null && Local is { Busy: false } && !ScopedByName && !OnlyUpdates && FileQuery.Length == 0 &&
        appliedFileFilter.Length == 0 && ChangedFiles.SelectedItems?.Count <= 1 && SelectedChanges() is [var row] &&
        (detail == null ? request != null : request == null && detail.Header.Change == row.Change && detail.Files.Count > 0);

    // A deletion has no content to fetch at that revision. Looking up the previous
    // revision or syncing to today's head is still valid for that path.
    private bool CanTakeFiles(P4HistoryRevision[] files) => DetailReady && fileName == NameQuery && Local is { Busy: false } &&
        files.Length > 0 && files.All(f => !f.IsPurged && f.Change == detail!.Header.Change);

    internal void UpdateButtons()
    {
        var busy = request != null;
        Loading.IsVisible = Stop.IsVisible = busy;
        Earlier.IsVisible = before != null;
        Earlier.IsEnabled = !busy;
        var pair = workspace != null && Changes.SelectedItems?.Count == 2;
        ChangeActions.IsEnabled = DetailReady || pair && !busy && CompareRequested != null;
        OnlyThisChange.IsVisible = BeforeThisChange.IsVisible = Snapshot.IsVisible = !pair && !compactActions;
        MoreChangeActions.IsVisible = compactActions && !pair;
        WorkspaceVersions.IsVisible = !pair;
        WorkspaceVersions.IsEnabled = DetailReady && detail!.Files.Count > 0;
        WorkspaceVersions.Content = ShowingWorkspaceVersions ? Tr("history.hideLocalVersions") : Tr("history.showLocalVersions");
        UpdatesOnly.IsVisible = !pair && (ShowingWorkspaceVersions || OnlyUpdates && detail != null);
        UpdatesOnly.IsEnabled = DetailReady && (ShowingWorkspaceVersions || OnlyUpdates);
        UpdatesOnly.Content = ShowingWorkspaceVersions ? Tr("history.updatesOnlyCount", updateCount) : Tr("history.updatesOnly");
        ReviewChange.Content = pair ? Tr("history.compareTwoChangesEllipsis") : Tr("history.diffWhole");
        ToolTip.SetTip(ReviewChange, pair ? Tr("history.compareSharedTooltip") : Tr("history.locateInDiffTooltip"));
        FileFilter.IsEnabled = detail != null || pair && !busy;
        FileFilter.PlaceholderText = pair ? Tr("history.filterShared") : Tr("history.filterThisChange");
        if (pair && SelectedChanges() is [var a, var b])
        {
            Header.Text = $"CL {Math.Min(a.Change, b.Change)} → CL {Math.Max(a.Change, b.Change)}";
            Body.Text = Tr("history.pairHint");
        }
        var files = SelectedFiles();
        var count = files.Length;
        var file = files is [var single] ? single : null;
        var ready = DetailReady && count > 0 && files.All(f => f.Change == detail!.Header.Change);
        var canGet = CanTakeFiles(files);
        OnlyThisChange.IsEnabled = BeforeThisChange.IsEnabled = Snapshot.IsEnabled = CanTakeChange;
        RestrictedScope.IsVisible = !compactActions && detail != null && (count > 1 || FileQuery.Length > 0 || ScopedByName || OnlyUpdates);
        ShowWholeChange.IsVisible = detail?.WholeFileCount is int total && (total != detail.Files.Count || fileName.Length > 0);
        ShowWholeChange.IsEnabled = DetailReady;
        MoreFileActions.IsVisible = compactActions;
        MoreFileActions.IsEnabled = DetailReady;
        Preview.IsVisible = !compactActions || count <= 1;
        Preview.Content = compactActions ? Tr("history.preview") : Tr("history.submittedRevisionButton");
        CompareLocal.IsVisible = FileHistory.IsVisible = GetBeforeFile.IsVisible = UndoFile.IsVisible = !compactActions;
        FileHistory.IsEnabled = ready && file != null;
        LocateRename.IsVisible = file?.Action is "move/add" or "move/delete";
        LocateRename.IsEnabled = ready;
        LocateRename.Content = file?.Action == "move/add" ? Tr("history.locateOldName") : Tr("history.locateNewName");
        Diff.Content = count > 1 ? Tr("history.selectedDiffCount", count) : Tr("history.diffPreviousButton");
        Diff.IsEnabled = ready && files.All(CanDiffSubmitted) && (count == 1 || ShowSelectionSummary != null);
        CompareLocal.IsEnabled = ready && file is { IsPurged: false };
        Preview.IsEnabled = ready && file is { IsAbsent: false, IsPurged: false };
        UndoFile.IsEnabled = canGet && file is { IsAbsent: false, Action: not "move/add" };
        GetFile.Content = count > 1 ? Tr("history.getSubmittedCount", count) : file != null ? Tr("history.getRevisionShort", file.Version.Revision) : Tr("history.getSubmitted");
        GetFile.IsEnabled = canGet && files.All(f => !f.IsAbsent);
        GetLatestFiles.IsVisible = !pair && ShowingWorkspaceVersions;
        GetLatestFiles.IsEnabled = canGet;
        GetBeforeFile.IsEnabled = canGet;
        GetBeforeFile.Content = count > 1 ? Tr("history.getBeforeCount", count) : Tr("history.getBefore");
        FileCount.Text = detail == null ? "" : Tr("history.selectedShown", count, ChangedFiles.ItemCount, detail.Files.Count);
        EmptyFiles.IsVisible = !busy && detail != null && ChangedFiles.ItemCount == 0;
        if (EmptyFiles.IsVisible)
        {
            (NoFilesMessage.Text, EmptyFileAction.Content) =
                OnlyUpdates && !ShowingWorkspaceVersions && detail!.Files.Count > 0 ? (Tr("history.noLocalVersionsYet"), Tr("history.reread")) :
                FileQuery.Length > 0 ? (Tr("history.noFilterMatch"), Tr("history.clearChangeFilter")) :
                OnlyUpdates && ShowingWorkspaceVersions ? (Tr("history.noUpdatesInScope"), Tr("history.viewOtherStates")) :
                (Tr("history.noFilesInScope"), "");
            EmptyFileAction.IsVisible = !string.IsNullOrEmpty(EmptyFileAction.Content as string);
        }
        EmptyChanges.IsVisible = !busy && emptySearch && Changes.ItemCount == 0 && !direct;
        if (EmptyChanges.IsVisible)
        {
            EmptyChangeMessage.Text = before != null ? Tr("history.noMatchLoadEarlier") :
                client.Length > 0 ? Tr("history.noMatchInWorkspace", client) : Tr("history.noMatch");
            SearchAllClients.IsVisible = before == null && client.Length > 0;
        }
    }

    void ClearDetail()
    {
        detail = null;
        selectionBeforeVersions = null;
        appliedFileFilter = "";
        Header.Text = Tr("history.selectAChange");
        ToolTip.SetTip(Header, null);
        Body.Text = "";
        filteringFiles = true;
        try { ChangedFiles.ItemsSource = null; }
        finally { filteringFiles = false; }
        UpdateButtons();
        FileSelectionChanged?.Invoke();
    }

    void SetList(IReadOnlySet<int>? select)
    {
        updating = true;
        Changes.ItemsSource = items.ToArray();
        P4ListMenu.RestoreSelection<P4Submission>(Changes, item => select?.Contains(item.Change) == true);
        if (Changes.SelectedIndex < 0 && items.Count > 0 && select is not { Count: > 0 }) Changes.SelectedIndex = 0;
        if (Changes.SelectedItem != null) Changes.ScrollIntoView(Changes.SelectedItem);
        updating = false;
    }

    Task SearchAsync(bool more, bool retain = false, TextBox? confirmed = null) => RunAsync(Tr("history.searchingByFolder"), async (ws, token) =>
    {
        var same = user == (Author.Text?.Trim() ?? "") && client == (ClientFilter.Text?.Trim() ?? "") &&
            words == (Description.Text?.Trim() ?? "") && fileName == NameQuery;
        retain &= same;
        more &= same;
        direct = false;
        returnTo = null;
        UpdateFilters();
        emptySearch = false;
        var depth = retain ? loadedChanges : 0;
        var selected = more || retain ? SelectedChanges().Select(c => c.Change).ToHashSet() : null;
        var keepFiles = !more && detail != null ? SelectedFiles() : null;
        var focusFiles = retain && ChangedFiles.IsKeyboardFocusWithin;
        if (!more)
        {
            items.Clear();
            SetList(null);
            ClearDetail();
            ChangeNumber.Text = "";
            user = Author.Text?.Trim() ?? "";
            client = ClientFilter.Text?.Trim() ?? "";
            words = Description.Text?.Trim() ?? "";
            fileName = NameQuery;
            before = null;
            loadedChanges = 0;
        }
        var canFocus = CaptureResultFocus(confirmed);
        var count = items.Count;
        // Bound a single keyword search on very active projects. The cursor
        // belongs to the last scanned server page, even if none matched.
        var scanned = 0;
        do
        {
            var page = await SubmittedAsync(ws, directory, user, before, token, client, range, fileName);
            token.ThrowIfCancellationRequested();
            scanned += page.Items.Count;
            items.AddRange(page.Items.Where(i => i.Description.Contains(words, StringComparison.OrdinalIgnoreCase)));
            before = page.Before;
        }
        while (before != null && (scanned < depth ||
            words.Length > 0 && items.Count == count && scanned < 500 ||
            retain && selected is { Count: > 0 } && selected.Min() < before && scanned < depth + HistoryPageSize));
        loadedChanges += scanned;
        emptySearch = items.Count == 0;
        SetList(selected);
        if (SelectedChanges() is [var row] && detail?.Header.Change != row.Change)
            await LoadChangeAsync(ws, row.Change, token, retain || keepFiles?.FirstOrDefault()?.Change == row.Change ? keepFiles : null);
        if (canFocus())
        {
            if (focusFiles && detail != null) P4ListMenu.FocusSelection(ChangedFiles);
            else if (!more) FocusList();
        }
        Result.Text = items.Count == 0 && before == null && client.Length > 0
            ? Tr("history.workspaceNoMatch", client)
            : Tr(before != null ? "history.changeCountCanLoadEarlier" : "history.changeCountReachedOldest", items.Count, scanned);
    });

    Task ReadNumberAsync(int number, string? depot = null, TextBox? confirmed = null,
        P4SubmissionDetails? resolved = null) => RunAsync(Tr("history.lookingUpChange"), async (ws, token) =>
    {
        SaveResults();
        UpdatesOnly.IsChecked = false;
        var keepFiles = depot == null && detail?.Header.Change == number ? SelectedFiles() : null;
        var focusFiles = ChangedFiles.IsKeyboardFocusWithin;
        if (keepFiles == null) FileFilter.Text = "";
        Author.Text = Description.Text = ClientFilter.Text = SearchFileName.Text = fileName = "";
        before = null;
        loadedChanges = 0;
        items.Clear();
        SetList(null);
        var canFocus = CaptureResultFocus(confirmed);
        await LoadChangeAsync(ws, number, token, keepFiles, depot, resolved);
        if (detail == null) return;
        items.Add(detail.Header);
        SetList(null);
        if (depot != null && ChangedFiles.SelectedItem == null)
        {
            if (canFocus()) P4ListMenu.FocusSelection(Changes);
            Result.Text = Tr("history.fileNotInCl", detail.Header.Change, DisplayPath(depot));
            return;
        }
        if (canFocus()) P4ListMenu.FocusSelection(focusFiles || depot != null ? ChangedFiles : Changes);
        Result.Text = detail.Header.Change == number ? Tr("history.clAllFiles", number) :
            Tr("common.submittedAs", number, detail.Header.Change);
    });

    async Task LoadChangeAsync(P4WorkspaceRecord ws, int number, CancellationToken token,
        P4HistoryRevision[]? keep = null, string? depot = null, P4SubmissionDetails? resolved = null)
    {
        ClearDetail();
        var found = direct ? resolved ?? await DescribeSubmissionAsync(ws, number, token) :
            await ReadSubmissionInScopeAsync(ws, number, directory, fileName, token);
        token.ThrowIfCancellationRequested();
        detail = found;
        var scope = fileName.Length == 0 ? Tr("history.inFolder") : Tr("history.matched");
        var count = found.WholeFileCount is int total && (total != found.Files.Count || fileName.Length > 0)
            ? Tr("history.scopeCount", scope, found.Files.Count, total) : Tr("common.fileCount", found.Files.Count);
        Header.Text = $"{found.Header.Label}  ·  {count}";
        ToolTip.SetTip(Header, found.Header.Client);
        Body.Text = found.Header.Description;
        FilterFiles(depot == null ? keep : found.Files.Where(f => f.Version.DepotPath == depot).ToArray());
        Result.Text = found.WholeFileCount == null ? Tr("history.wholeListHint")
            : fileName.Length > 0 ? Tr("history.nameFilterHint", fileName)
            : Tr("history.folderFilterHint");
    }

    // Query only when asked. A CL can touch thousands of files outside the folder being browsed.
    static async Task<P4SubmissionDetails> WithWorkspaceVersionsAsync(P4WorkspaceRecord ws,
        P4SubmissionDetails original, CancellationToken token)
    {
        var mapped = new Dictionary<string, P4LocalFile?>(StringComparer.Ordinal);
        foreach (var batch in original.Files.Select(file => file.Version.DepotPath).Distinct().Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            foreach (var file in await FileStatusAsync(ws, batch, token).ConfigureAwait(false))
                if (!mapped.TryAdd(file.Depot, file)) mapped[file.Depot] = null;
        }
        return original with
        {
            Files = original.Files.Select(row => row with
            {
                WorkspaceStamp = !mapped.TryGetValue(row.Version.DepotPath, out var file) ? new(Tr("history.unmapped")) :
                    file == null ? new(Tr("history.multipleLocalMappings")) : P4SubmissionStamp.ForFile(row, file),
            }).ToArray(),
        };
    }

    void OnEmptyFileAction(object? sender, RoutedEventArgs e)
    {
        if (!DetailReady) return;
        if (OnlyUpdates && !ShowingWorkspaceVersions) ToggleWorkspaceVersions(detail!.Header.Change);
        else if (FileQuery.Length > 0) FileFilter.Clear();
        else if (OnlyUpdates)
        {
            UpdatesOnly.IsChecked = false;
            OnUpdatesOnly(null, e);
        }
    }

    void OnUpdatesOnly(object? sender, RoutedEventArgs e)
    {
        if (!DetailReady) return;
        FilterFiles(SelectedFiles());
        Result.Text = OnlyUpdates
            ? Tr("history.updatesHint")
            : Tr("history.restoredScope");
        FocusFileList();
    }

    void OnWorkspaceVersions(object? sender, RoutedEventArgs e) => ToggleWorkspaceVersions(detail?.Header.Change);

    void ToggleWorkspaceVersions(int? number)
    {
        if (!DetailReady || detail is not { } current || current.Header.Change != number) return;
        if (ShowingWorkspaceVersions)
        {
            showVersions = false;
            UpdatesOnly.IsChecked = false;
            ClearWorkspaceVersions(current);
            Result.Text = Tr("history.hidLocalVersions");
        }
        else
        {
            showVersions = true;
            _ = ReadWorkspaceVersionsAsync(current);
        }
    }

    void ClearWorkspaceVersions(P4SubmissionDetails current)
    {
        detail = current with { Files = current.Files.Select(f => f with { WorkspaceStamp = null }).ToArray() };
        FilterFiles(SelectedFiles());
    }

    internal void RefreshWorkspaceVersions()
    {
        if (detail is not { } current) return;
        if (request != null && readingVersions == request.Token)
        {
            request.Cancel();
            request = null;
        }
        else if (!ShowingWorkspaceVersions) return;
        // Once a sync has run the old stamps must disappear, even if fstat fails or is cancelled.
        if (ShowingWorkspaceVersions) ClearWorkspaceVersions(current);
        if (DetailReady) _ = ReadWorkspaceVersionsAsync(detail!, showHint: false);
        else UpdateButtons();
    }

    Task ReadWorkspaceVersionsAsync(P4SubmissionDetails current, bool showHint = true) =>
        RunAsync(Tr("history.readingHave"), (ws, token) => ApplyWorkspaceVersionsAsync(ws, current, token, showHint));

    async Task ApplyWorkspaceVersionsAsync(P4WorkspaceRecord ws, P4SubmissionDetails current, CancellationToken token,
        bool showHint = false)
    {
        readingVersions = token;
        P4SubmissionDetails result;
        try { result = await WithWorkspaceVersionsAsync(ws, current, token); }
        finally { if (readingVersions == token) readingVersions = null; }
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(current, detail)) return;
        var focusList = ChangedFiles.IsKeyboardFocusWithin;
        var keep = OnlyUpdates && !ShowingWorkspaceVersions ? selectionBeforeVersions : SelectedFiles();
        detail = result;
        updateCount = result.Files.Count(f => f.WorkspaceStamp?.NeedsUpdate == true);
        FilterFiles(keep);
        if (focusList) FocusFileList();
        if (showHint) Result.Text = Tr("history.stampHint");
    }

    void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updating || workspace == null) return;
        if (SelectedChanges() is [var row])
            _ = RunAsync(Tr("history.readingCl", row.Change), (ws, token) => LoadChangeAsync(ws, row.Change, token));
        else
        {
            request?.Cancel();
            request = null;
            ClearDetail();
            Result.Text = Changes.SelectedItems?.Count switch
            {
                2 => Tr("history.twoSelected"),
                > 2 => Tr("history.nSelected", Changes.SelectedItems.Count),
                _ => "",
            };
        }
    }

    void OnFileChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (filteringFiles) return;
        UpdateButtons();
        FileSelectionChanged?.Invoke();
    }
    void OnSearch(object? sender, RoutedEventArgs e) => _ = SearchAsync(false, confirmed: sender as TextBox);
    void OnEarlier(object? sender, RoutedEventArgs e) => _ = SearchAsync(true);
    void OnStop(object? sender, RoutedEventArgs e) => request?.Cancel();
    void OnRoot(object? sender, RoutedEventArgs e)
    {
        if (workspace is not { } ws) return;
        directory = WorkspacePath(ws, ws.Root);
        _ = SearchAsync(false);
    }

    void OnNumber(object? sender, RoutedEventArgs e)
    {
        SaveResults();
        if (P4Submission.TryNumber(ChangeNumber.Text, out var n))
            _ = ReadNumberAsync(n, confirmed: sender as TextBox);
        else
        {
            request?.Cancel();
            request = null;
            items.Clear();
            before = null;
            SetList(null);
            ClearDetail();
            Result.Text = Tr("history.invalidChangeNumber");
        }
    }

    void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (sender == Author && e.Key == Key.Down && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            OnChooseAuthor(sender, e);
        }
        else if (e.Key == Key.Enter) { e.Handled = true; OnSearch(sender, e); }
    }
    void OnNumberKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OnNumber(sender, e); }
    }
    void OnReview(object? sender, RoutedEventArgs e)
    {
        if (DetailReady) Review(detail!.Header.Change);
        else CompareChanges(SelectedChanges());
    }

    void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (P4ListMenu.IsRow(e)) OnPreview(Preview, e);
    }

    void OnPreview(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true } || !DetailReady) return;
        if (sender == Diff && SelectedFiles().Length > 1)
        {
            ShowSelectionSummary?.Invoke();
            return;
        }
        if (SelectedFiles() is not [var file]) return;
        if (sender == Diff) PreviewRequested?.Invoke(file, HistoryStart.Previous);
        else if (IsSubmittedAsset(file))
            PreviewRequested?.Invoke(file, sender == CompareLocal ? HistoryStart.Local : HistoryStart.Inspect);
        else _ = CompareSubmittedAsync(file, sender == CompareLocal);
    }

    void OnGetFile(object? sender, RoutedEventArgs e) =>
        _ = GetSelectedAsync(SelectedFiles(), latest: sender == GetLatestFiles, beforeChange: sender == GetBeforeFile);

    // Recheck the exact list captured when the menu opened. Neither a refresh
    // nor a later filter may turn this gesture into an operation on other paths.
    bool SameSelection(P4HistoryRevision[] files) => DetailReady && files.Length > 0 &&
        files.All(f => f.Change == detail!.Header.Change) && files.SequenceEqual(SelectedFiles());

    async Task GetSelectedAsync(P4HistoryRevision[] files, bool latest, bool beforeChange = false)
    {
        if (!SameSelection(files) || !CanTakeFiles(files) || (!latest && !beforeChange && files.Any(f => f.IsAbsent)) ||
            workspace is not { } ws || Local is not { } local) return;
        var result = await local.GetSubmittedFilesAsync(ws, files, latest, beforeChange);
        if (workspace == ws && result != null) Result.Text = result;
    }

    void OnLocateRename(object? sender, RoutedEventArgs e)
    {
        if (SelectedFiles() is [var file]) _ = LocateRenameAsync(file);
    }

    async Task LocateRenameAsync(P4HistoryRevision file)
    {
        if (!SameSelection([file]) || detail is not { } current || file.Action is not ("move/add" or "move/delete")) return;
        var toNew = file.Action == "move/delete";
        P4HistoryRevision? match = null;
        P4SubmissionDetails? whole = null;
        await RunAsync(Tr("history.checkingRename"), async (ws, token) =>
        {
            using var source = new P4ChangelistSource();
            if (toNew && !file.CanFollowNewName) throw new IOException(Tr("history.noPreviousOnOldPath"));
            var history = await source.ReadHistoryRevisionAsync(ws.Root, ws.ToConnection(), file.RenameSource, token);
            var other = toNew ? history.MovedInto : history.MovedFrom;
            if (other == null) throw new IOException(Tr("history.renameNotUnique"));
            var peer = toNew ? other : other with { Revision = checked(other.Revision + 1) };
            var action = toNew ? "move/add" : "move/delete";
            bool IsPeer(P4HistoryRevision row) => row.Change == file.Change && row.Action == action && row.Version == peer;
            token.ThrowIfCancellationRequested();
            match = ChangedFiles.Items.OfType<P4HistoryRevision>().SingleOrDefault(IsPeer);
            if (match != null) return;
            whole = await DescribeSubmissionAsync(ws, file.Change, token);
            token.ThrowIfCancellationRequested();
            match = whole.Files.SingleOrDefault(IsPeer) ??
                throw new IOException(Tr("history.renameNotFound"));
        });
        if (match == null || !ReferenceEquals(current, detail) || !SameSelection([file])) return;
        if (whole != null)
        {
            await OpenWholeChangeAsync(file.Change, match.Version.DepotPath, whole);
            return;
        }
        ChangedFiles.SelectedItem = match;
        FocusFileList();
        Result.Text = $"{(toNew ? Tr("common.newName") : Tr("common.oldName"))} · {match.DisplaySpec}";
    }

    void OnUndoFile(object? sender, RoutedEventArgs e) => _ = UndoFileAsync(SelectedFiles(), false);

    async Task UndoFileAsync(P4HistoryRevision[] files, bool restore)
    {
        if (!SameSelection(files) || !UndoFile.IsEnabled || files is not [var file] ||
            workspace is not { } ws || Local is not { Busy: false } local) return;
        var result = await local.UndoRevisionAsync(ws, file.Version, restore);
        if (workspace == ws && result != null) Result.Text = result;
    }

    async void OnGetChange(object? sender, RoutedEventArgs e)
    {
        if (detail != null) await GetChangeAsync(detail.Header.Change, sender != Snapshot, sender == BeforeThisChange);
    }

    async Task GetChangeAsync(int number, bool only, bool beforeChange = false)
    {
        if (!CanTakeChange || workspace is not { } ws || Local == null || SelectedChanges() is not [var row] || row.Change != number) return;
        var result = await Local.GetChangeAsync(ws, directory, number, only, beforeChange);
        if (workspace == ws && result != null) Result.Text = result;
    }

    public void Dispose() => Reset();
}
