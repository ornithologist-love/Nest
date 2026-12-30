using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView
{
    P4Submission[] SelectedChanges() => Changes.SelectedItems?.OfType<P4Submission>().ToArray() ?? [];
    P4HistoryRevision[] SelectedFiles() => ChangedFiles.SelectedItems?.OfType<P4HistoryRevision>().ToArray() ?? [];

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (workspace == null) return false;
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left && returnTo != null)
        {
            OnReturn(null, e);
            return true;
        }
        if (e.KeyModifiers == P4ListMenu.CtrlShift && e.Key == Key.F)
        {
            SearchFileName.Focus();
            SearchFileName.SelectAll();
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.Control) return false;
        TextBox? field = e.Key switch
        {
            Key.G => ChangeNumber,
            Key.F when ChangedFiles.IsKeyboardFocusWithin || FileFilter.IsKeyboardFocusWithin => FileFilter,
            Key.F => Description,
            _ => null
        };
        if (field == null) return false;
        field.Focus();
        field.SelectAll();
        return true;
    }

    void OnListNavigation(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (sender == ChangedFiles && e.Key == Key.Left)
        {
            P4ListMenu.FocusSelection(Changes);
            e.Handled = true;
        }
        else if (sender == Changes && e.Key == Key.Right && DetailReady && ChangedFiles.ItemCount > 0)
        {
            FocusFileList();
            e.Handled = true;
        }
    }

    void FilterFiles(P4HistoryRevision[]? keep)
    {
        if (detail == null) return;
        var text = FileQuery;
        // While refreshing fstat, a filtered list stays empty. Never expose the whole
        // CL or restore a different file just because the sync stamps are in flight.
        selectionBeforeVersions = OnlyUpdates && !ShowingWorkspaceVersions ? keep : null;
        var visible = text.Length == 0 && !OnlyUpdates ? detail.Files :
            detail.Files.Where(f => (!OnlyUpdates || f.WorkspaceStamp?.NeedsUpdate == true) && MatchesFile(f, text)).ToArray();
        var retained = keep?.Where(f => f.Change == detail.Header.Change).Select(f => f.Version).ToHashSet();
        filteringFiles = true;
        try
        {
            appliedFileFilter = text;
            ChangedFiles.ItemsSource = visible;
            P4ListMenu.RestoreSelection<P4HistoryRevision>(ChangedFiles, row => retained?.Contains(row.Version) == true);
            // A fresh CL can show the first file. A filter, refresh or exact
            // lookup must not silently replace a hidden selection with it.
            if (keep == null && visible.Count > 0) ChangedFiles.SelectedIndex = 0;
            if (ChangedFiles.SelectedItem != null) ChangedFiles.ScrollIntoView(ChangedFiles.SelectedItem);
        }
        finally { filteringFiles = false; }
        UpdateButtons();
        FileSelectionChanged?.Invoke();
    }

    void OnFilterFiles(object? sender, TextChangedEventArgs e)
    {
        if (FileQuery == appliedFileFilter) return;
        var focusList = ChangedFiles.IsKeyboardFocusWithin;
        FilterFiles(SelectedFiles());
        if (focusList) FocusFileList();
    }

    void OnFileFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) FileFilter.Clear();
        if (SelectedChanges() is [_, _] pair)
        {
            P4ListMenu.FocusSelection(Changes);
            if (e.Key == Key.Enter) CompareChanges(pair);
            return;
        }
        if (FileQuery != appliedFileFilter) FilterFiles(SelectedFiles());
        if (e.Key == Key.Enter && ChangedFiles.SelectedIndex < 0 && ChangedFiles.ItemCount > 0) ChangedFiles.SelectedIndex = 0;
        FocusFileList();
    }

    void OnClientChanged(object? sender, TextChangedEventArgs e) =>
        ClearClient.IsVisible = !string.IsNullOrWhiteSpace(ClientFilter.Text);

    void OnClearClient(object? sender, RoutedEventArgs e)
    {
        ClientFilter.Clear();
        _ = SearchAsync(false);
    }

    void FilterChanges(string author = "", string clientName = "")
    {
        Author.Text = author;
        ClientFilter.Text = clientName;
        _ = SearchAsync(false);
    }

    void OnMine(object? sender, RoutedEventArgs e)
    {
        if (workspace is { } ws) FilterChanges(string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User);
    }

    void OnClear(object? sender, RoutedEventArgs e)
    {
        range = null;
        Description.Clear();
        UpdatesOnly.IsChecked = false;
        SearchFileName.Clear();
        FileFilter.Clear();
        FilterChanges();
    }

    void Review(int change)
    {
        var depot = SelectedFiles() is [var file] && file.Change == change ? file.Version.DepotPath : null;
        ReviewRequested?.Invoke(change, depot);
    }

    void OnChangeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (P4ListMenu.IsRow(e) && SelectedChanges() is [var row]) Review(row.Change);
    }

    void OnFileHistory(object? sender, RoutedEventArgs e)
    {
        if (DetailReady && SelectedFiles() is [var file]) PreviewRequested?.Invoke(file, HistoryStart.List);
    }

    void Copy(string text) => _ = P4ListMenu.CopyAsync(this, text, message => Result.Text = message);

    void BuildChangeMenu(P4ListMenu menu)
    {
        if (workspace == null) return;
        var changes = SelectedChanges();
        if (changes is [var row])
        {
            menu.Add(Tr("history.diffWholeCl", row.Change), () => Review(row.Change), Key.D);
            menu.Add(Tr("history.viewSubmittedFiles"), FocusFileList, Key.Enter,
                KeyModifiers.None, detail?.Header.Change == row.Change && ChangedFiles.ItemCount > 0);
            if (ShowWholeChange.IsVisible)
                menu.Add(Tr("history.viewAllFiles"), () => OnShowWholeChange(null, new()), enabled: ShowWholeChange.IsEnabled);
            AddWorkspaceMenu(menu, row.Change);
            menu.Group();
            // A pointer selection can start "describe" just before the popup opens.
            // Bind sync actions to the row itself, never the previous detail.
            var canGet = CanTakeChange;
            menu.Add(Tr("history.getOnlyThisCl", row.Change), () => _ = GetChangeAsync(row.Change, true), enabled: canGet);
            menu.Add(Tr("history.getBeforeCl", row.Change), () => _ = GetChangeAsync(row.Change, true, beforeChange: true), enabled: canGet);
            menu.Add(Tr("history.folderToThisTime"), () => _ = GetChangeAsync(row.Change, false), enabled: canGet);
            menu.Group();
            if (row.User.Length > 0) menu.Add(Tr("history.onlyUserChanges", row.User), () => FilterChanges(row.User));
            if (row.Client.Length > 0) menu.Add(Tr("history.onlyThisWorkspace"), () => FilterChanges(clientName: row.Client));
        }
        else if (changes.Length == 2)
            menu.Add(Tr("history.compareTwoChangesEllipsis"), () => CompareChanges(changes), Key.D,
                enabled: request == null && CompareRequested != null);
        if (changes.Length > 0)
        {
            menu.Group();
            menu.Add(Tr("common.copyChangeNumber"), () => Copy(string.Join(", ", changes.Select(c => c.Change))), Key.C);
            menu.Add(Tr("common.copyDescription"), () => Copy(string.Join(Environment.NewLine, changes.Select(c => c.Description))));
            menu.Add(Tr("history.copyAuthor"), () => Copy(string.Join(Environment.NewLine, changes.Select(c => c.User).Distinct())));
            menu.Add(Tr("history.copyChangeDetails"), () => Copy(string.Join(Environment.NewLine + Environment.NewLine,
                changes.Select(c => $"{c.Label}  ·  {c.Client}{Environment.NewLine}{c.Description}"))));
        }
        menu.Group();
        menu.Add(Tr("history.chooseAuthorEllipsis"), () => OnChooseAuthor(null, new()));
        menu.Add(Tr("history.searchFileAcross"), () => { SearchFileName.Focus(); SearchFileName.SelectAll(); }, Key.F, P4ListMenu.CtrlShift);
        menu.Add(Tr("history.findDescription"), () => { Description.Focus(); Description.SelectAll(); }, Key.F);
        menu.Add(Tr("history.goToCl"), () => { ChangeNumber.Focus(); ChangeNumber.SelectAll(); }, Key.G);
        menu.Add(Tr("history.searchByRange"), () => OnRange(null, new()));
        if (returnTo != null) menu.Add(Tr("history.returnResults"), () => OnReturn(null, new()), Key.Left, KeyModifiers.Alt);
        menu.Add(Tr("common.refresh"), Refresh, Key.F5, KeyModifiers.None);
    }

    void AddWorkspaceMenu(P4ListMenu menu, int number)
    {
        menu.Add(WorkspaceVersions.Content!.ToString()!, () => ToggleWorkspaceVersions(number),
            Key.V, P4ListMenu.CtrlShift, WorkspaceVersions.IsEnabled);
        if (UpdatesOnly.IsVisible)
            menu.Add(OnlyUpdates ? Tr("history.cancelUpdatesFilter") : Tr("history.updatesOnlyCount", updateCount), () =>
            {
                if (!DetailReady || detail!.Header.Change != number) return;
                UpdatesOnly.IsChecked = !OnlyUpdates;
                OnUpdatesOnly(null, new());
            }, enabled: UpdatesOnly.IsEnabled);
    }

    void BuildFileMenu(P4ListMenu menu)
    {
        if (workspace is not { } ws || !DetailReady) return;
        var files = SelectedFiles();
        if (files is [var file])
        {
            void Show(HistoryStart start)
            {
                if (SameSelection(files)) PreviewRequested?.Invoke(file, start);
            }

            menu.Add(Tr("common.viewSubmittedRevision", file.Version.Revision), () => OnPreview(Preview, new()),
                Key.Enter, KeyModifiers.None, Preview.IsEnabled);
            menu.Add(Tr("common.diffWithPrevious"), () => Show(HistoryStart.Previous), Key.D, enabled: Diff.IsEnabled);
            menu.Add(Tr("history.compareLocalReadOnly"), () => OnPreview(CompareLocal, new()), enabled: CompareLocal.IsEnabled);
            menu.Add(Tr("common.fileHistory"), () => Show(HistoryStart.List), Key.T);
            if (LocateRename.IsVisible)
                menu.Add(LocateRename.Content!.ToString()!, () => _ = LocateRenameAsync(file));
            menu.Submenu(Tr("common.moreHistory"), history =>
            {
                history.Add(Tr("common.chooseRevision"), () => Show(HistoryStart.Compare), Key.D, P4ListMenu.CtrlShift, Diff.IsEnabled);
                history.Add(Tr("common.diffWithHave"), () => Show(HistoryStart.Have), enabled: Diff.IsEnabled);
                history.Add(Tr("common.diffWithHead"), () => Show(HistoryStart.Head), enabled: Diff.IsEnabled);
                var image = P4ChangelistSource.HasPictureHistory(file.Version.DepotPath);
                var timeline = Preview.IsEnabled && Diff.IsEnabled && (image || P4ChangelistSource.IsHistoryText(file));
                if (image) history.Add(Tr("common.findByImage"), () => Show(HistoryStart.Pictures), enabled: timeline);
                history.Add(P4ListMenu.TimelineLabel(file.Version.DepotPath), () => Show(HistoryStart.Timeline), Key.T, P4ListMenu.CtrlShift, timeline);
                history.Add(Tr("common.historyBeforeRename"), () => Show(HistoryStart.PreviousName), Key.R, P4ListMenu.CtrlShift);
            });
            menu.Add(Tr("history.locateInWholeDiff"), () => Review(file.Change));
        }
        else if (files.Length > 1)
            menu.Add(Tr("history.selectedDiffSummary", files.Length), () => OnPreview(Diff, new()), Key.D, enabled: Diff.IsEnabled);

        if (files.Length > 0)
        {
            const KeyModifiers ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
            menu.Group();
            menu.Add(GetFile.Content!.ToString()!, () => _ = GetSelectedAsync(files, false), Key.G, ctrlAlt, GetFile.IsEnabled);
            menu.Add(GetBeforeFile.Content!.ToString()!, () => _ = GetSelectedAsync(files, false, beforeChange: true),
                Key.B, ctrlAlt, GetBeforeFile.IsEnabled);
            menu.Add(Tr("common.syncSelected"), () => _ = GetSelectedAsync(files, true), Key.G, P4ListMenu.CtrlShift, CanTakeFiles(files));
            if (files is [var single])
            {
                menu.Add(Tr("common.saveOutside", single.Version.Revision), () => SaveCopy(files), Key.S, enabled: Preview.IsEnabled);
                menu.Submenu(Tr("common.undoAndFix"), undo =>
                {
                    undo.Add(Tr("common.undoChange"), () => _ = UndoFileAsync(files, false), enabled: UndoFile.IsEnabled);
                    undo.Add(Tr("common.fixWithRevision", single.Version.Revision), () => _ = UndoFileAsync(files, true),
                        enabled: UndoFile.IsEnabled);
                });
                menu.Group();
                menu.Submenu(Tr("common.locationAndCheckout"), locations =>
                {
                    AddFileLocations?.Invoke(locations, single.Version.DepotPath);
                    locations.Add(Tr("common.viewLocks"), () => _ = P4CheckoutDialog.ShowAsync(this,
                        ws.Root, ws.ToConnection(), single.Version.DepotPath));
                });
            }
            menu.Submenu(Tr("common.copy"), copy =>
            {
                copy.Add(Tr("common.copyFileName"), () => Copy(string.Join(Environment.NewLine, files.Select(f =>
                    Path.GetFileName(P4ChangelistSource.DisplayPath(f.Version.DepotPath))))), Key.C);
                copy.Add(Tr("common.copyDepotPath"), () => Copy(string.Join(Environment.NewLine, files.Select(f => f.Version.DepotPath))),
                    Key.C, P4ListMenu.CtrlShift);
                copy.Add(Tr("common.copyRevisionPath"), () => Copy(string.Join(Environment.NewLine, files.Select(f => f.Version.Spec))));
                copy.Add(Tr("common.copyLocalPath"), () => CopyLocalPaths(files), Key.C, ctrlAlt);
                copy.Add(Tr("common.copyChangeNumber"), () => Copy(files[0].Change.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            });
        }
        menu.Group();
        AddWorkspaceMenu(menu, detail!.Header.Change);
        menu.Add(Tr("history.selectAllVisible"), () => P4ListMenu.RestoreSelection<P4HistoryRevision>(ChangedFiles, _ => true),
            Key.A, enabled: ChangedFiles.ItemCount > 0);
        menu.Add(Tr("history.filterFilesInChange"), () => { FileFilter.Focus(); FileFilter.SelectAll(); }, Key.F);
        if (FileQuery.Length > 0) menu.Add(Tr("history.clearFileFilter"), () => FileFilter.Clear());
        menu.Add(Tr("history.backToChanges"), () => P4ListMenu.FocusSelection(Changes), Key.Left, KeyModifiers.None);
        menu.Add(Tr("common.refresh"), Refresh, Key.F5, KeyModifiers.None);
    }

    void SaveCopy(P4HistoryRevision[] files)
    {
        if (!SameSelection(files) || files is not [var file] || !Preview.IsEnabled ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        _ = RunAsync(Tr("history.savingRevision"), async (ws, token) =>
        {
            var message = await LocalFilesView.SaveHistoryCopyAsync(owner, ws.Root, ws.ToConnection(), file.Version, token);
            token.ThrowIfCancellationRequested();
            Result.Text = message ?? Tr("common.saveCancelled");
        });
    }

    void CopyLocalPaths(P4HistoryRevision[] files)
    {
        if (!SameSelection(files)) return;
        _ = RunAsync(Tr("history.findingLocalPaths"), async (ws, token) =>
        {
            var service = new P4WorkspaceService();
            var paths = files.Select(f => f.Version.DepotPath).ToArray();
            var local = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var batch in paths.Chunk(64))
            {
                var result = await service.ResolvePathsAsync(ws, batch, token);
                token.ThrowIfCancellationRequested();
                if (!result.Success) throw new IOException(result.Detail);
                foreach (var mapping in result.Value.Where(m => !m.Unmapped))
                {
                    var path = P4ChangelistSource.WorkspacePath(ws, mapping.LocalPath);
                    if (!local.TryAdd(mapping.DepotFile, path) && !P4ChangelistSource.LocalPaths.Equals(local[mapping.DepotFile], path))
                        throw new IOException(Tr("common.multipleMappings"));
                }
            }
            if (!paths.All(local.ContainsKey)) throw new IOException(Tr("common.someNotInWorkspace"));
            await P4ListMenu.CopyAsync(this, string.Join(Environment.NewLine, paths.Select(path => local[path])),
                message => { if (!token.IsCancellationRequested) Result.Text = message; });
        });
    }
}
