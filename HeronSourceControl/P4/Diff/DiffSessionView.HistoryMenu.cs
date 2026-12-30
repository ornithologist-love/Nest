using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class DiffSessionView
{
    private async Task FetchHistoryWithProtectionAsync(P4AssetRevision version)
    {
        if (disposed || historyRequest != null || GetRevision == null ||
            (historyPath != null && (!HistoryAddressCurrent || version.DepotPath != historyPath))) return;
        using var request = BeginHistoryRequest(Tr("diff.checkingLocal"));
        try
        {
            var message = await GetHistoryRevisionAsync(version, request.Token);
            if (!disposed) HistoryStatus.Text = message;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!disposed) HistoryStatus.Text = error.GetBaseException().Message; }
        finally { FinishHistoryRequest(); }
    }

    internal static async Task ShowProtectedHistoryComparisonAsync(Window owner, P4ChangelistSource source,
        P4WorkspaceRecord ws, P4HistoryRevision row, CancellationToken token)
    {
        var view = new DiffSessionView();
        view.LockRevisionInputs();
        view.ConfigureHistory(source, ws.Root, ws.ToConnection());
        var back = P4FileReview.Button(Tr("common.close"));
        var body = new Grid { RowDefinitions = new("*,Auto"), Children = { view, back } };
        Grid.SetRow(back, 1);
        var dialog = P4FileReview.Dialog(Tr("common.oldVsLocalReadOnly"), body, 1000, 690);
        async Task CompareDraftAsync()
        {
            await view.LoadFileHistoryAsync(row.Version.DepotPath, HistoryStart.Local, row.Version);
            if (view.disposed || view.result == null && view.TextDocument == null) return;
            view.HistoryPanel.IsVisible = false;
            view.HistoryToggle.Focus();
        }
        var opened = Task.CompletedTask;
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (!e.Handled && (view.HandleHistoryShortcut(e) || view.HandleShortcut(e))) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        dialog.Opened += (_, _) => opened = CompareDraftAsync();
        try { await P4FileReview.ShowAsync<bool>(owner, dialog, back, token); }
        finally { view.Dispose(); await opened; }
    }

    private async Task SaveSelectedHistoryCopyAsync(P4AssetRevision version)
    {
        if (historyConnection is not { } connection || historyWorkspace is not { } root ||
            TopLevel.GetTopLevel(this) is not Window owner || historyRequest != null || disposed) return;
        using var request = BeginHistoryRequest(Tr("diff.preparingSave"));
        try
        {
            var message = await LocalFilesView.SaveHistoryCopyAsync(owner, root, connection, version, request.Token);
            if (!disposed) HistoryStatus.Text = message ?? Tr("common.saveCancelled");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!disposed) HistoryStatus.Text = error.GetBaseException().Message; }
        finally { FinishHistoryRequest(); }
    }

    internal static DecodedText? DecodeSubmittedText(byte[]? bytes)
    {
        if (bytes == null) return null;
        var value = DecodeText(bytes, perforceText: true, out var encoding);
        if (value == null || value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f' or '\u0085')))
            throw new InvalidDataException(Tr("diff.unsupportedText"));
        return new(value, encoding);
    }

    private P4HistoryRevision[] SelectedRevisions() =>
        HistoryRows.SelectedItems?.OfType<P4HistoryRevision>().OrderBy(r => r.Version.Revision).ToArray() ?? [];

    private string? DescribeHistoryDrag(P4HistoryRevision a, P4HistoryRevision b)
    {
        if (disposed || busy || historyRequest != null || !HistoryAddressCurrent ||
            displayedHistoryFilter != (HistoryFilter.Text?.Trim() ?? "") ||
            a.Version.DepotPath != historyPath || b.Version.DepotPath != historyPath ||
            a.Version == b.Version || a.IsAbsent && b.IsAbsent ||
            !P4ChangelistSource.CanDiffSubmitted(a) || !P4ChangelistSource.CanDiffSubmitted(b)) return null;
        var first = Math.Min(a.Version.Revision, b.Version.Revision);
        var last = Math.Max(a.Version.Revision, b.Version.Revision);
        return Tr("common.diffRange", first, last);
    }

    private string? displayedHistoryFilter;

    private void ShowHistoryRows(IEnumerable<P4AssetRevision> preferred, string? refreshResult = null)
    {
        var keep = preferred.ToHashSet();
        var query = HistoryFilter.Text?.Trim() ?? "";
        displayedHistoryFilter = query;
        int? exact = query.StartsWith('#') && TryHistoryNumber(query, out var number) ? number : null;
        var visible = P4ChangelistSource.IncludeUndoBacklinks(historyRows).Where(r =>
            exact.HasValue ? r.Version.Revision == exact.Value : query.Length == 0 ||
            r.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || r.Action.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            r.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Version.Revision == historyHave || r.Version.Revision == historyHead
                ? r with { IsHave = r.Version.Revision == historyHave, IsHead = r.Version.Revision == historyHead } : r)
            .ToArray();
        HistoryRows.ItemsSource = visible;
        P4ListMenu.RestoreSelection<P4HistoryRevision>(HistoryRows, row => keep.Contains(row.Version));
        if (HistoryRows.SelectedIndex < 0 && visible.Length > 0) HistoryRows.SelectedIndex = 0;
        if (HistoryRows.SelectedItem is { } current) HistoryRows.ScrollIntoView(current);
        var notice = historyRows.Count == 0 ? Tr("diff.noVisibleRevisions") :
            historyRows[^1].Version.Revision <= historyCursor
                ? Tr("diff.locatedIsolated", historyRows[^1].Version.Revision) : null;
        HistoryStatus.Text = refreshResult == null
            ? notice ?? Tr("diff.historyVisible", visible.Length, historyRows.Count)
            : notice == null ? refreshResult : $"{refreshResult} {notice}";
    }

    private void ChooseComparison(bool withLocal)
    {
        if (historyRequest != null || historyPath == null || HistoryLeft.ItemsSource == null) return;
        FollowHistory.IsChecked = false;
        var choices = HistoryLeft.ItemsSource.Cast<HistoryChoice>();
        if (withLocal)
        {
            HistoryLeft.SelectedItem = historyHave.HasValue
                ? choices.First(c => c.Have && c.Depot == historyPath)
                : choices.First(c => c.Head && c.Depot == historyPath);
            HistoryRight.SelectedItem = choices.First(c => c.Local == historyPath);
        }
        else
        {
            SetSelectedHistorySide(HistoryLeft);
            HistoryRight.SelectedItem = choices.First(c => c.Head && c.Depot == historyPath);
        }
        HistoryStatus.Text = Tr("diff.pickThenCompare");
        var target = withLocal ? HistoryLeft : HistoryRight;
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || !target.IsEffectivelyVisible || !target.IsEffectivelyEnabled) return;
            target.Focus();
            target.IsDropDownOpen = true;
        }, DispatcherPriority.Loaded);
    }

    private void OnHistoryFilter(object? sender, TextChangedEventArgs e)
    {
        // Clear() can deliver TextChanged after a history read has already
        // applied the same filter and displayed the rename result.
        if (historySource == null || historyRequest != null || displayedHistoryFilter == (HistoryFilter.Text?.Trim() ?? "")) return;
        var focusList = HistoryRows.IsKeyboardFocusWithin;
        ShowHistoryRows(SelectedRevisions().Select(row => row.Version));
        if (focusList) P4ListMenu.FocusSelection(HistoryRows);
    }

    private async void OnHistoryFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) HistoryFilter.Clear();
        else if (historyPath != null && HistoryFilter.Text?.Trim().StartsWith('#') == true &&
            TryHistoryNumber(HistoryFilter.Text, out var revision))
        {
            await JumpToHistoryVersionAsync(new(historyPath, revision));
            return;
        }
        P4ListMenu.FocusSelection(HistoryRows);
    }

    internal bool HandleHistoryShortcut(KeyEventArgs e)
    {
        if (disposed || historySource == null || !IsKeyboardFocusWithin) return false;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.T)
        {
            if (!HistoryPanel.IsVisible)
            {
                if (HistoryImages.IsVisible) OnToggleImageHistory(null, e);
                else OnHistoryToggle(null, e);
            }
            if (HistoryRows.SelectedItem != null) P4ListMenu.FocusSelection(HistoryRows);
            else if (historyRequest == null) HistoryDepotInput.Focus();
            return true;
        }
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F5)
        {
            if (!HistoryPanel.IsKeyboardFocusWithin && !HistoryToggle.IsFocused && !ToggleImageHistory.IsFocused) return false;
            if (HistoryImages.IsVisible) SetImageHistory(true);
            else HistoryPanel.IsVisible = true;
            RefreshHistory();
            return true;
        }
        if (!HistoryPanel.IsKeyboardFocusWithin) return false;
        if (HistoryRows.IsKeyboardFocusWithin && e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D &&
            HistoryRows.SelectedItems?.Count > 2)
        {
            HistoryStatus.Text = Tr("diff.ctrlDHint");
            return true;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.G && JumpHistory.IsEnabled && e.Source is not TextBox)
        {
            OnJumpHistory(null, e);
            return true;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F)
        {
            HistoryFilter.Focus();
            HistoryFilter.SelectAll();
            return true;
        }
        return false;
    }

    private void RefreshHistory()
    {
        if (historyRequest != null || historyPath != null && !HistoryAddressCurrent) return;
        if (historyPath != null) HistoryDepotInput.Text = historyPath;
        _ = ReadHistoryPathAsync(refresh: true);
    }

    private void OnHistoryDoubleTap(object? sender, TappedEventArgs e)
    {
        if (P4ListMenu.IsRow(e) && InspectHistory.IsEnabled) OnInspectHistory(sender, e);
    }

    private async Task JumpToHistoryVersionAsync(P4AssetRevision version)
    {
        if (disposed || historyRequest != null || busy || !HistoryAddressCurrent) return;
        if (historyPath == version.DepotPath && historyRows.Any(r => r.Version == version))
        {
            HistoryFilter.Clear();
            ShowHistoryRows([version]);
            AlignHistoryPair();
            P4ListMenu.FocusSelection(HistoryRows);
            return;
        }
        HistoryDepotInput.Text = version.Spec;
        await ReadHistoryPathAsync();
    }

    private async Task ChooseUndoneVersionAsync(P4UndoRange range, string label)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var input = new NumericUpDown { Minimum = range.First, Maximum = range.Last, Value = range.First, Increment = 1, FormatString = "0" };
        var jump = P4FileReview.Button(Tr("diff.jump"), primary: true);
        var back = P4FileReview.Button(Tr("common.cancel"));
        var panel = new StackPanel { Margin = new(18), Spacing = 10, Children =
            { P4FileReview.Note(Tr("diff.enterRevisionInRange", label)), input, P4FileReview.Line(back, jump) } };
        var dialog = P4FileReview.Dialog(Tr("diff.jumpUndone"), panel, 520, 220);
        jump.Click += (_, _) =>
        {
            if (input.Value is decimal value && value == decimal.Truncate(value) && value >= range.First && value <= range.Last)
                dialog.Close(true);
        };
        if (await P4FileReview.ShowAsync<bool>(owner, dialog, back, CancellationToken.None) == true && input.Value is decimal revision)
            await JumpToHistoryVersionAsync(new(range.DepotPath, (int)revision));
    }

    private void AddUndoLinks(P4ListMenu menu, P4HistoryRevision row, string path)
    {
        foreach (var target in row.UndoneBy)
        {
            var label = target.DepotPath == path ? $"#{target.Revision}" : P4ChangelistSource.DisplayPath(target.Spec);
            menu.Add(Tr("diff.jumpUndoneLabel", label), () => _ = JumpToHistoryVersionAsync(target));
        }
        foreach (var range in row.Undid)
        {
            if (range.Last - range.First >= 8)
            {
                var label = range.Label(path);
                menu.Add(Tr("diff.jumpUndoneEllipsis", label), () => _ = ChooseUndoneVersionAsync(range, label));
                continue;
            }
            foreach (var revision in Enumerable.Range(range.First, range.Last - range.First + 1))
            {
                var target = new P4AssetRevision(range.DepotPath, revision);
                var label = target.DepotPath == path ? $"#{revision}" : P4ChangelistSource.DisplayPath(target.Spec);
                menu.Add(Tr("diff.jumpUndoneShort", label), () => _ = JumpToHistoryVersionAsync(target));
            }
        }
    }

    private void BuildHistoryMenu(P4ListMenu menu)
    {
        if (historyRequest != null || disposed || !HistoryAddressCurrent || historyPath is not { } path) return;
        var rows = SelectedRevisions();
        if (rows is [var row])
        {
            menu.Add(Tr("diff.readOnlyPreview"), () => OnInspectHistory(null, new()), Key.Enter, KeyModifiers.None, InspectHistory.IsEnabled);
            menu.Add(Tr("common.diffWithPrevious"), () => OnCompareToPrevious(null, new()), Key.D, enabled: CompareToPrevious.IsEnabled);
            menu.Add(Tr("diff.diffWithNext"), () => OnCompareToNext(null, new()), enabled: CompareToNext.IsEnabled);
            menu.Add(Tr("common.diffWithLocal"), () => OnCompareToLocal(null, new()), enabled: CompareToLocal.IsEnabled);
            menu.Add(Tr("common.diffWithHave"), () => OnCompareToHave(null, new()), enabled: CompareToHave.IsEnabled);
            menu.Add(Tr("common.diffWithHead"), () => OnCompareToHead(null, new()), enabled: CompareToHead.IsEnabled);
            menu.Add(Tr("common.chooseRevision"), () => ChooseComparison(false), Key.D, P4ListMenu.CtrlShift, !row.IsPurged);
            menu.Submenu(Tr("diff.setCompareRevisions"), pair =>
            {
                pair.Add(Tr("diff.setAsLeft"), () => SetSelectedHistorySide(HistoryLeft), enabled: !row.IsPurged);
                pair.Add(Tr("diff.setAsRight"), () => SetSelectedHistorySide(HistoryRight), enabled: !row.IsPurged);
            });
            menu.Group();
            if (GetRevision != null)
                menu.Add(Tr("common.getRevisionNumber", row.Version.Revision), () => _ = FetchHistoryWithProtectionAsync(row.Version),
                    Key.G, KeyModifiers.Control | KeyModifiers.Alt, GetSelectedRevision.IsEnabled);
            if (historyConnection != null && historyWorkspace != null)
                menu.Add(Tr("common.saveOutside", row.Version.Revision), () => _ = SaveSelectedHistoryCopyAsync(row.Version),
                    Key.S, enabled: !row.IsAbsent && !row.IsPurged);
        }
        else if (rows.Length == 2)
            menu.Add(Tr("common.diffRange", rows[0].Version.Revision, rows[1].Version.Revision),
                () => OnCompareToPrevious(null, new()), Key.D, enabled: CompareToPrevious.IsEnabled);
        else if (rows.Length > 2)
            menu.Add(Tr("diff.diffEnds", rows[0].Version.Revision, rows[^1].Version.Revision),
                () => OnCompareHistoryEnds(null, new()), enabled: CompareHistoryEnds.IsEnabled);

        menu.Add(Tr("diff.specifyRevision"), () => OnJumpHistory(null, new()), Key.G, enabled: JumpHistory.IsEnabled);
        if (GetLatest != null && rows.Length > 0)
            menu.Add(Tr("common.syncToHead"), () => OnHistoryLatest(null, new()), Key.G, P4ListMenu.CtrlShift, GetLatestHistory.IsEnabled);

        if (rows is [var one])
        {
            menu.Group();
            if (ViewSubmission != null)
                menu.Add(Tr("common.viewSubmittedChange", one.Change), () => ViewSubmission(one.Change, one.Version.DepotPath));
            if (P4ChangelistSource.HasPictureHistory(path))
                menu.Add(Tr("common.findByImage"), () => _ = ShowTimelineAsync(pictures: true), enabled: ShowTimeline.IsEnabled);
            menu.Add(P4ListMenu.TimelineLabel(path), () => _ = ShowTimelineAsync(), Key.T, P4ListMenu.CtrlShift, ShowTimeline.IsEnabled);
            menu.Add(Tr("common.historyBeforeRename"), () =>
            {
                if (one.MovedFrom != null) OnFollowRename(null, new());
                else _ = ReadHistoryPathAsync(previousName: true);
            }, Key.R, P4ListMenu.CtrlShift);
            if (one.CanFollowNewName)
                menu.Add(Tr("diff.historyAfterRename"), () =>
                {
                    if (SelectedRevisions() is [var selected] && selected.Version == one.Version) OnFollowNewName(null, new());
                });
            if (UndoRevision != null || one.UndoneBy.Count > 0 || one.Undid.Count > 0)
                menu.Submenu(Tr("common.undoAndFix"), undo =>
                {
                    if (UndoRevision != null)
                    {
                        undo.Add(Tr("diff.undoRevision", one.Version.Revision), () => OnUndoSelected(UndoSelected, new()), enabled: UndoSelected.IsEnabled);
                        undo.Add(Tr("diff.fixWithRevision", one.Version.Revision), () => OnUndoSelected(RestoreSelected, new()), enabled: RestoreSelected.IsEnabled);
                        undo.Group();
                    }
                    AddUndoLinks(undo, one, path);
                });
            if (AddFileLocations != null || historyWorkspace != null && historyConnection != null)
                menu.Submenu(Tr("common.locationAndCheckout"), locations =>
                {
                    if (historyWorkspace is { } root && historyConnection is { } connection)
                        locations.Add(Tr("common.viewLocks"), () => _ = P4CheckoutDialog.ShowAsync(this, root, connection, path));
                    AddFileLocations?.Invoke(locations, path);
                });
        }
        menu.Group();
        void Copy(string text) => _ = P4ListMenu.CopyAsync(this, text, message => HistoryStatus.Text = message);
        if (rows.Length > 0)
            menu.Submenu(Tr("common.copy"), copy =>
            {
                copy.Add(Tr("common.copyChangeNumber"), () => Copy(string.Join(", ", rows.Select(r => r.Change).Distinct())), Key.C);
                copy.Add(Tr("common.copyDescription"), () => Copy(string.Join(Environment.NewLine, rows.Select(r => r.Description))));
                copy.Add(Tr("common.copyDepotPath"), () => Copy(path), Key.C, P4ListMenu.CtrlShift);
                copy.Add(Tr("common.copyRevisionPath"), () => Copy(string.Join(Environment.NewLine, rows.Select(r => r.Version.Spec))));
            });
        menu.Add(Tr("diff.refreshHistory"), RefreshHistory, Key.F5, KeyModifiers.None);
    }
}
