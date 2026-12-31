using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    internal Func<IEnumerable<string>>? DraftPaths { set => LocalFiles.Drafts = value; }
    internal Func<Window?>? WorkspaceWindow { set => LocalFiles.WorkspaceWindow = value; }
    internal event Action<P4WorkspaceRecord>? FilesChanged;
    internal event Action<P4WorkspaceRecord, P4LoginProblem>? AuthenticationFailed;
    internal P4Bookmark[] Bookmarks { get => LocalFiles.Bookmarks; set => LocalFiles.Bookmarks = value; }

    internal P4ChangeFileActions? ActionsFor(P4ChangelistAsset asset, Action showHome)
    {
        if (SelectedWorkspace is not { } ws || asset.Connection == null ||
            !AssetWorkspace.MatchesLoginTarget(ws, asset.WorkspaceDirectory, asset.Connection)) return null;
        return new(version => LocalFiles.GetRevisionAsync(ws, version),
            version => LocalFiles.GetHistoryLatestAsync(ws, version),
            () => LocalFiles.GetSubmittedPathsAsync(ws, [asset.DepotPath], asset.Change, beforeChange: true),
            (version, restore) => LocalFiles.UndoRevisionAsync(ws, version, restore),
            (number, depot) => OpenChangelistRequested?.Invoke(ws, number, depot),
            (number, depot) => { showHome(); ShowSubmitted(ws.Root, number, depot: depot); },
            (depot, start, focus) =>
            {
                if (disposed || SelectedWorkspace != ws || openingSubmit || LocalFiles.Busy) return;
                showHome();
                ShowFileHistory(ws, depot, start, focus);
            },
            (menu, depot) => AddFileLocations(menu, depot, ws, showHome));
    }

    private void ConnectLocalFiles()
    {
        MovePendingButton.Click += async (_, _) => await MoveSelectedFilesAsync(SelectedPendingFiles());
        ShelvePendingButton.Click += async (_, _) => await ShelvePendingAsync();
        UnshelvePendingButton.Click += async (_, _) => await UnshelvePendingAsync();
        SharedShelfButton.Click += async (_, _) => await TakeSharedShelfAsync();
        RevertPendingButton.Click += async (_, _) => await RevertPendingAsync(false);
        PendingTree.SelectionChanged += (_, _) =>
        {
            UpdateSubmitButton();
            if (page == Page.Pending) FollowSelection();
        };
        Submitted.FileSelectionChanged += () => { if (page == Page.Submitted) FollowSelection(); };
        Submitted.ShowSelectionSummary += () =>
        {
            if (page != Page.Submitted || disposed) return;
            ClosePreview();
            SummaryAll.IsChecked = false;
            if (FollowDiff.IsChecked == true) FollowSelection();
            else FollowDiff.IsChecked = true;
            Submitted.FocusFileList();
        };
        SetupSummary();
        FollowDiff.IsCheckedChanged += (_, _) =>
        {
            ClosePreview();
            LayoutFileSummary();
            if (page == Page.Submitted) Submitted.FocusFileList();
            else P4ListMenu.FocusSelection(PendingTree);
        };
        PendingHeaderBar.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 350;
            Grid.SetRow(PendingHeaderButtons, compact ? 1 : 0);
            Grid.SetColumn(PendingHeaderButtons, compact ? 0 : 1);
            Grid.SetColumnSpan(PendingHeaderButtons, compact ? 3 : 1);
            PendingHeaderBar.RowSpacing = compact ? 5 : 0;
        };
        LocalFiles.BookmarksChanged += () => PreferencesChanged?.Invoke(SelectedWorkspace?.Name, viewMode);
        LocalFiles.BusyChanged += SetWorkspaceBusy;
        LocalFiles.SyncViewLifetime = lifetime.Token;
        LocalFiles.SyncFollowUpRequested += (ws, file) => _ = OpenSyncFollowUpAsync(ws, file);
        CancelSync.Click += (_, _) => LocalFiles.CancelSync();
        LocalFiles.SyncStatus += status =>
        {
            CancelSync.IsVisible = status != null && !LocalFiles.IsVisible;
            if (CancelSync.IsVisible) SummaryText.Text = status;
            else if (status == null && !LocalFiles.IsVisible) SummaryText.Text = Tr("pending.refreshingWorkspace");
        };
        LocalFiles.ApplyRevertedEdits = ApplyRevertedEdits;
        LocalFiles.Edited = () => !disposed && SelectedWorkspace is { } ws ? RefreshAfterEditAsync(ws) : Task.CompletedTask;
        LocalFiles.PreviewSource = peekSource;
        LocalFiles.PreviewRequested += (file, history) =>
        {
            if (SelectedWorkspace is not { } ws) return;
            if (history) ShowFileHistory(ws, file.Depot);
            else _ = OpenPeekAsync(ws, file.Pending, local: true);
        };
        LocalFiles.SubmitRequested += files =>
        {
            if (SelectedWorkspace is not { } ws || files.Length == 0) return;
            if (files.Any(f => f.ChangeNumber != files[0].ChangeNumber))
                LocalFiles.SetMessage(Tr("submit.selectOneCl"), true);
            else _ = OpenNativeSubmitAsync(ws, files[0].ChangeNumber, files);
        };
        LocalFiles.SubmittedRequested += (folder, number) => ShowSubmitted(folder, number);
        LocalFiles.PendingRequested += ShowPendingFile;
        LocalFiles.HistoryRequested += (path, start, version) =>
        {
            if (SelectedWorkspace is { } ws) ShowFileHistory(ws, path, start, version);
        };
        Submitted.Local = LocalFiles;
        Submitted.ReviewRequested += (number, depot) =>
        {
            if (SelectedWorkspace is { } ws) OpenChangelistRequested?.Invoke(ws, number, depot);
        };
        Submitted.CompareRequested += (older, newer) =>
        {
            if (page == Page.Submitted && SelectedWorkspace is { } ws)
                OpenHistoryPanel(ws, newer.DepotPath, view => view.CompareRevisionsAsync(older, newer));
        };
        Submitted.PreviewRequested += (row, start) =>
        {
            if (SelectedWorkspace is { } ws) ShowFileHistory(ws, row.Version.DepotPath, start,
                start == HistoryStart.PreviousName ? null : row.Version);
        };
        Submitted.AddFileLocations = (menu, depot) => AddFileLocations(menu, depot, SelectedWorkspace);
        UpdateMode();
    }

    private Task RefreshWorkspaceAsync(P4WorkspaceRecord ws, CancellationTokenSource cts) =>
        Task.WhenAll(WatchPendingAuthenticationAsync(ws, cts), LocalFiles.IsVisible ? LocalFiles.RefreshAsync() : Task.CompletedTask);

    private async Task WatchPendingAuthenticationAsync(P4WorkspaceRecord ws, CancellationTokenSource request)
    {
        await LoadPendingForWorkspaceAsync(ws, request);
        // The pending transport converts authentication failures to an overlay instead of throwing here.
        if (disposed || request.IsCancellationRequested || ws != SelectedWorkspace || currentSnapshot != null ||
            !Directory.Exists(ws.Root) || string.IsNullOrWhiteSpace(ws.P4Port) || string.IsNullOrWhiteSpace(ws.ToConnection().User)) return;
        try
        {
            var problem = await P4ChangelistSource.InspectWorkspaceLoginAsync(ws.Root, ws.ToConnection(), request.Token);
            if (!disposed && !request.IsCancellationRequested && ws == SelectedWorkspace && problem != P4LoginProblem.None)
                AuthenticationFailed?.Invoke(ws, problem);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { /* Leave the original overlay in place for non-authentication failures. */ }
    }

    internal async Task RefreshAfterLoginAsync(P4WorkspaceRecord ws)
    {
        // Let an interrupted operation finish its own cleanup; only refresh reads afterward.
        while (!disposed && ws == SelectedWorkspace && LocalFiles.Busy)
            await Task.Delay(75, lifetime.Token);
        if (disposed || ws != SelectedWorkspace) return;
        if (page == Page.Submitted) Submitted.Refresh();
        await RefreshPendingAsync();
    }

    private async Task OpenSyncFollowUpAsync(P4WorkspaceRecord ws, P4SyncEntry entry)
    {
        if (disposed || ws != SelectedWorkspace || LocalFiles.Busy || openingSubmit) return;
        try
        {
            var path = P4ChangelistSource.WorkspacePath(ws, entry.Path);
            var rows = await P4ChangelistSource.FileStatusAsync(ws, [P4ChangelistSource.LocalSpec(ws, path)], lifetime.Token);
            if (disposed || ws != SelectedWorkspace || LocalFiles.Busy || openingSubmit) return;
            var file = rows.SingleOrDefault(f => P4ChangelistSource.LocalPaths.Equals(f.Path, path));
            if (entry.Outcome == P4SyncOutcome.Resolve && file is { Open: true, Unresolved: true })
            {
                await ShowPendingFileAsync(file.Depot);
                if (!disposed && ws == SelectedWorkspace && page == Page.Pending &&
                    SelectedPendingFiles() is [var selected] && selected.DepotPath == file.Depot)
                    await ResolvePendingAsync([selected], conflictsOnly: true);
                return;
            }
            ClosePreview();
            Submitted.Reset();
            page = Page.Files;
            UpdateMode();
            await LocalFiles.LocateAsync(path);
            if (!disposed && ws == SelectedWorkspace && entry.Outcome == P4SyncOutcome.Protected)
                LocalFiles.SetMessage(Tr("pending.reviewProtectedLocal"));
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }

    private bool restoreListFocus;
    private void SetWorkspaceBusy(bool busy)
    {
        if (busy)
            restoreListFocus = !Peek.IsVisible && (PendingTree.IsKeyboardFocusWithin || LocalFiles.ListHasFocus ||
                Submitted.IsKeyboardFocusWithin && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox);
        WorkspaceToolbar.IsEnabled = !busy;
        PendingList.IsEnabled = !busy;
        Submitted.IsEnabled = !busy;
        if (!busy && page == Page.Submitted) Submitted.UpdateButtons();
        TreePanel.IsEnabled = LocalFiles.IsEnabled = !openingSubmit;
        RefreshButton.IsEnabled = !busy && !LoadingBar.IsVisible;
        SubmitNotice.IsEnabled = FollowDiff.IsEnabled = !busy;
        if (!busy && restoreListFocus)
        {
            restoreListFocus = false;
            // A local operation re-enables the list after the busy notification.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && !Peek.IsVisible && !LocalFiles.Busy && !openingSubmit && IsEffectivelyVisible &&
                    TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
                    FocusCurrentList();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        FollowSelection();
        UpdateSubmitButton();
    }

    internal bool Embedded { get; set; }

    private void UpdateMode()
    {
        if (page != Page.Pending && onlySubmittedPaths != null)
        {
            onlySubmittedPaths = null;
            UpdateSubmitLinks();
            RebuildTree(retain: false);
        }
        SetFoldersVisible(page != Page.Pending || preferences.FoldersVisible);
        WorkspaceToolbar.IsVisible = WorkspaceStatus.IsVisible = !Embedded || page != Page.Pending;
        LocalFiles.IsVisible = localMode && SelectedWorkspace != null;
        Submitted.IsVisible = page == Page.Submitted && SelectedWorkspace != null;
        FilesMode.Classes.Set("active", localMode);
        PendingMode.Classes.Set("active", page == Page.Pending);
        SubmittedMode.Classes.Set("active", page == Page.Submitted);
        PendingTools.IsVisible = PendingList.IsVisible = PendingSubmit.IsVisible = page == Page.Pending;
        if (LocalFiles.IsVisible || Submitted.IsVisible) HideOverlay();
        LayoutFileSummary();
        UpdateSubmitButton();
    }

    private void OnFilesMode(object? sender, RoutedEventArgs e)
    {
        if (localMode) return;
        ShowFiles();
        if (LocalFiles.IsVisible) _ = LocalFiles.RefreshAsync();
    }

    private void ShowFiles()
    {
        if (localMode) return;
        ClosePreview();
        Submitted.Reset();
        page = Page.Files;
        UpdateMode();
        if (currentSnapshot != null) UpdatePendingSummary(currentSnapshot);
    }

    private void OnPendingMode(object? sender, RoutedEventArgs e)
    {
        Submitted.Reset();
        page = Page.Pending;
        UpdateMode();
        _ = RefreshPendingAsync();
    }

    internal void ShowPendingFile(string depot) => _ = ShowPendingFileAsync(depot);

    private async Task ShowPendingFileAsync(string depot)
    {
        if (SelectedWorkspace == null || disposed || LocalFiles.Busy || openingSubmit) return;
        ClosePreview();
        Submitted.Reset();
        page = Page.Pending;
        onlySubmittedPaths = null;
        UpdateSubmitLinks();
        PendingTree.SelectedItems?.Clear();
        UpdateMode();
        PendingTree.Focus();
        await RefreshPendingAsync(depot);
    }

    private void RevealPendingFile(string depot)
    {
        // Resolve by exact Depot path on the fresh snapshot, not a cached CL number.
        var owner = currentSnapshot?.Changelists.FirstOrDefault(cl => cl.Files.Any(f => f.DepotPath == depot));
        if (owner == null)
        {
            SummaryText.Text = Tr("pending.checkoutGone", P4ChangelistSource.DisplayPath(depot));
            return;
        }
        PendingTreeNode? Root() => roots.FirstOrDefault(n => n.ChangeNumber == owner.Number);
        if (Root()?.MatchedFiles.Any(f => f.DepotPath == depot) != true)
        {
            FilterInput.Clear();
            RebuildTree(retain: false);
        }
        var target = Root()?.RevealOpenedFile(depot);
        if (target == null)
        {
            FilterInput.Text = depot;
            RebuildTree(retain: false);
            target = Root()?.RevealOpenedFile(depot);
        }
        RefreshVisibleRows(target);
        if (target == null)
        {
            SummaryText.Text = Tr("pending.fileInChange", owner.DisplayNumber);
            return;
        }
        P4ListMenu.FocusSelection(PendingTree);
    }

    internal void NavigatePage(Key key)
    {
        if (LocalFiles.Busy || openingSubmit || disposed) return;
        if (key == Key.D0) OnFilesMode(null, new());
        else if (key == Key.D2) OnSubmittedMode(null, new());
        else OnPendingMode(null, new());
        FocusCurrentList(returnFromPeek: false);
    }

    private void OnSubmittedMode(object? sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is { } ws) ShowSubmitted(ws.Root, null, resume: true);
    }

    private void ShowSubmitted(string folder, int? number, bool resume = false, string? depot = null)
    {
        if (SelectedWorkspace is not { } ws || disposed || LocalFiles.Busy || openingSubmit) return;
        ClosePreview();
        page = Page.Submitted;
        UpdateMode();
        if (currentSnapshot != null) UpdatePendingSummary(currentSnapshot);
        Submitted.Open(ws, folder, number, resume, depot);
    }

    private void AddFileLocations(P4ListMenu menu, string depot, P4WorkspaceRecord? ws, Action? showHome = null,
        bool includePending = true)
    {
        if (ws == null || SelectedWorkspace != ws) return;
        void Navigate(bool pending)
        {
            if (SelectedWorkspace != ws || LocalFiles.Busy || openingSubmit || disposed) return;
            showHome?.Invoke();
            if (pending) ShowPendingFile(depot);
            else _ = ShowLocalFileAsync(depot, false);
        }

        menu.Add(Tr("pending.locateLocalFile"), () => Navigate(false));
        if (includePending && currentSnapshot?.Changelists.Any(c => c.Files.Any(f => f.DepotPath == depot)) == true)
            menu.Add(Tr("common.locatePending"), () => Navigate(true));
        menu.Add(Tr("common.showInExplorer"), () =>
        {
            if (ws == SelectedWorkspace) _ = ShowLocalFileAsync(depot, true);
        }, Key.S, P4ListMenu.CtrlShift);
    }

    internal void LocateLocalFile(string depot) => _ = ShowLocalFileAsync(depot, false);

    private async Task ShowLocalFileAsync(string depotPath, bool explorer)
    {
        if (SelectedWorkspace is not { } ws || disposed || openingSubmit || LocalFiles.Busy) return;
        var originalPage = page;
        try
        {
            var path = await pendingService.ResolveLocalPathAsync(ws, depotPath, lifetime.Token);
            if (disposed || page != originalPage || ws != SelectedWorkspace || openingSubmit || LocalFiles.Busy) return;
            if (string.IsNullOrEmpty(path)) throw new IOException(Tr("common.notMapped"));
            path = P4ChangelistSource.WorkspacePath(ws, path);
            if (explorer)
            {
                if (!File.Exists(path) && !Directory.Exists(Path.GetDirectoryName(path)))
                    throw new IOException(Tr("pending.localMissingSync"));
                var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
                return;
            }
            ClosePreview();
            Submitted.Reset();
            page = Page.Files;
            UpdateMode();
            if (currentSnapshot != null) UpdatePendingSummary(currentSnapshot);
            await LocalFiles.LocateAsync(path);
        }
        catch (Exception error)
        {
            if (!disposed && ws == SelectedWorkspace) SummaryText.Text = error.GetBaseException().Message;
        }
    }

    private void FocusCurrentList(bool returnFromPeek = true)
    {
        if (LocalFiles.IsVisible) LocalFiles.FocusList();
        else if (Submitted.IsVisible) Submitted.FocusList(returnFromPeek);
        else P4ListMenu.FocusSelection(PendingTree);
    }

    private bool CanUsePendingSelection(IReadOnlyList<PendingTreeNode> nodes) =>
        page == Page.Pending && !LoadingBar.IsVisible && !LocalFiles.Busy && !openingSubmit &&
        currentSnapshot is { } snapshot && snapshot.Workspace == SelectedWorkspace &&
        nodes.Count > 0 && nodes.All(n => !n.InShelf && !n.IsMore && (!n.IsChangelist || n.MatchedFiles.Count > 0));

    private void UpdateSubmitButton()
    {
        var nodes = SelectedNodes;
        var submitCl = SelectedSubmitCl(nodes);
        PendingSubmit.IsEnabled = submitCl != null;
        if (page == Page.Pending)
        {
            var ready = !disposed && !LoadingBar.IsVisible && !LocalFiles.Busy && !openingSubmit &&
                currentSnapshot?.Workspace == SelectedWorkspace && SelectedWorkspace != null;
            PendingTools.IsEnabled = ready;
            SharedShelfButton.IsEnabled = !string.IsNullOrWhiteSpace(SelectedWorkspace?.Stream);
            MovePendingButton.IsEnabled = RevertPendingButton.IsEnabled = CanUsePendingSelection(nodes);
            ShelvePendingButton.IsEnabled = ready && CanShelvePending();
            UnshelvePendingButton.IsEnabled = ready && CanUnshelvePending();
        }
        PendingSubmit.Content = submitCl == null ? Tr("common.openSubmit") :
            Tr("pending.submitTitle", submitCl.IsDefault ? "default" : $"CL {submitCl.DisplayNumber}");
    }

    private PendingChangelistItem? SelectedSubmitCl(IReadOnlyList<PendingTreeNode> nodes) =>
        CanUsePendingSelection(nodes) && nodes.All(n => n.ChangeNumber == nodes[0].ChangeNumber)
            ? currentSnapshot!.Changelists.FirstOrDefault(cl => cl.Number == nodes[0].ChangeNumber && cl.Files.Count > 0)
            : null;

    private void OnPendingSubmit(object? sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is { } ws && SelectedSubmitCl(SelectedNodes) is { } cl)
            _ = OpenNativeSubmitAsync(ws, cl.Number);
    }

    private PendingFileItem[] SelectedPendingFiles()
    {
        var nodes = SelectedNodes;
        if (!CanUsePendingSelection(nodes)) return [];
        return nodes.SelectMany(n => n.OpenedFiles()).DistinctBy(f => f.DepotPath, StringComparer.Ordinal).ToArray();
    }

    private bool ApplyRevertedEdits(P4WorkspaceRecord ws, HashSet<string> paths)
    {
        if (currentSnapshot is not { } snapshot || snapshot.Workspace != ws || loadCts != null || SubmitNotice.IsVisible)
            return false;
        if (paths.Count == 0) return true;
        currentSnapshot = snapshot with
        {
            Changelists = snapshot.Changelists.Select(cl => cl with
            {
                Files = cl.Files.Where(f => !paths.Contains(f.DepotPath)).ToArray()
            }).ToArray()
        };
        RebuildTree();
        FilesChanged?.Invoke(ws);
        return true;
    }

    private async Task RevertPendingAsync(bool unchangedOnly)
    {
        var files = SelectedPendingFiles();
        if (files.Length == 0) return;
        ClosePreview();
        SummaryText.Text = Tr("common.checkingRevert");
        var result = await LocalFiles.RevertAsync(unchangedOnly, files);
        if (!disposed && result != null) SummaryText.Text = result;
    }

    private async Task ResolvePendingAsync(PendingFileItem[] files, bool conflictsOnly = false)
    {
        ClosePreview();
        var result = await LocalFiles.ResolveAsync(files, conflictsOnly);
        if (!disposed && result != null) SummaryText.Text = result;
    }

    internal void OnActivated()
    {
        if (submitCheck == null || openingSubmit || disposed || LocalFiles.Busy || SelectedWorkspace is not { } ws ||
            submitCheck.Workspace != ws || submitStatus?.SubmittedNumber != null) return;
        _ = CheckSubmitResultAsync();
        FilesChanged?.Invoke(ws);
    }
}
