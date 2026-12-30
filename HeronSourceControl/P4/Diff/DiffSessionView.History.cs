using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace HeronUAssetDiff;

internal enum HistoryStart { List, Timeline, Pictures, PreviousName, Inspect, Previous, Local, Have, Head, Compare }

public sealed partial class DiffSessionView
{
    private P4ChangelistSource? historySource;
    private P4WorkspaceConnection? historyConnection;
    private string? historyWorkspace;
    private HistoryOriginal? historyOriginal;
    private bool historyHidOriginal;
    private bool CanRestoreHistory => historyFiles != null || HistoryImages.IsVisible || historyHidOriginal;
    private readonly List<P4HistoryRevision> historyRows = [];
    private string? historyPath;
    internal Action<string?>? HistoryPathChanged { get; set; }
    private int? historyCursor;
    private int? historyHead;
    private int? historyHave;
    private CancellationTokenSource? historyRequest;
    private P4StagedAssetPair? historyFiles;
    private P4AssetRevision? displayedImage;
    private bool inspectingRevision;
    private bool temporarilyLockedInputs;
    internal Func<P4AssetRevision, Task<string?>>? GetRevision { get; set; }
    internal Func<P4AssetRevision, Task<string?>>? GetLatest { get; set; }
    internal Func<P4AssetRevision, bool, Task<string?>>? UndoRevision { get; set; }
    internal Action<int, string>? ViewSubmission { get; set; }
    internal Action<P4ListMenu, string>? AddFileLocations { get; set; }

    internal async Task CompareRevisionsAsync(P4AssetRevision older, P4AssetRevision newer)
    {
        if (disposed || historyRequest != null || busy || historySource == null) return;
        HistoryPanel.IsVisible = true;
        if (older.DepotPath != newer.DepotPath || older.ShelvedChange != 0 || newer.ShelvedChange != 0 ||
            older.Revision < 1 || newer.Revision < 1 || older.Revision == newer.Revision)
        {
            HistoryStatus.Text = Tr("diff.pickTwoRevisions");
            return;
        }
        if (older.Revision > newer.Revision) (older, newer) = (newer, older);
        HistoryDepotInput.Text = older.DepotPath;
        HistoryRows.Selection.Clear();
        await ReadHistoryPathAsync(focus: older, secondFocus: newer);
        if (disposed || !HistoryAddressCurrent || SelectedRevisions() is not [var before, var after] ||
            before.Version != older || after.Version != newer) return;
        await ShowHistoryComparisonAsync(RowChoice(before, older.DepotPath), RowChoice(after, newer.DepotPath));
    }

    internal async Task LoadFileHistoryAsync(string path, HistoryStart start, P4AssetRevision? version)
    {
        HistoryPanel.IsVisible = true;
        HistoryDepotInput.Text = path;
        var focus = version ?? (historyOriginal?.Asset?.Right is { ShelvedChange: 0 } right ? right : null);
        await ReadHistoryPathAsync(previousName: start == HistoryStart.PreviousName, focus: focus);
        if (disposed || (historyPath != path && start != HistoryStart.PreviousName)) return;
        if (version != null && (HistoryRows.SelectedItem as P4HistoryRevision)?.Version != version)
        {
            HistoryStatus.Text = Tr("diff.revisionNotFound", version.Spec);
            return;
        }
        if (start == HistoryStart.List) return;
        if (start == HistoryStart.Compare) ChooseComparison(focus == null);
        else if (start is HistoryStart.Timeline or HistoryStart.Pictures) await ShowTimelineAsync(start == HistoryStart.Pictures);
        else if (version != null && HistoryRows.SelectedItem is P4HistoryRevision exact)
        {
            HistoryChoice? target = start switch
            {
                HistoryStart.Head => new("Head", Head: true, Depot: path),
                HistoryStart.Have => new("Have", Have: true, Depot: path),
                HistoryStart.Local => new(Tr("common.local"), Local: path),
                _ => null
            };
            await ShowHistoryComparisonAsync(RowChoice(exact, path), target, start == HistoryStart.Previous);
        }
    }

    private void OnShowChange(object? sender, RoutedEventArgs e)
    {
        if (HistoryRows.SelectedItem is P4HistoryRevision row) ViewSubmission?.Invoke(row.Change, row.Version.DepotPath);
    }

    private async void OnUndoSelected(object? sender, RoutedEventArgs e)
    {
        if (UndoRevision == null || disposed || historyRequest != null || !HistoryAddressCurrent ||
            SelectedRevisions() is not [{ IsAbsent: false, IsPurged: false } row]) return;
        using var request = BeginHistoryRequest(Tr("diff.checkingUndo"));
        try
        {
            var message = await UndoRevision(row.Version, sender == RestoreSelected);
            if (!disposed) HistoryStatus.Text = message;
        }
        catch (Exception error) { if (!disposed) HistoryStatus.Text = error.GetBaseException().Message; }
        finally { FinishHistoryRequest(); }
    }

    private async void OnGetRevision(object? sender, RoutedEventArgs e)
    {
        var version = sender == GetDisplayedImage ? displayedImage :
            SelectedRevisions() is [{ IsAbsent: false, IsPurged: false } row] ? row.Version : null;
        if (version != null) await FetchHistoryWithProtectionAsync(version);
    }

    private async Task<int?> ReadHistoryHaveAsync(string path, CancellationToken token)
    {
        if (historySource == null || historyWorkspace == null) return null;
        try { return await historySource.ReadHaveRevisionAsync(historyWorkspace, historyConnection, path, token); }
        // History can be viewed outside the current client mapping.
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or TimeoutException) { return null; }
    }

    private async Task<string?> GetHistoryRevisionAsync(P4AssetRevision version, CancellationToken token)
    {
        if (GetRevision == null) return null;
        var message = await GetRevision(version);
        if (disposed || message == null || historyPath != version.DepotPath) return message;
        var actual = await ReadHistoryHaveAsync(version.DepotPath, token);
        if (disposed || historyHave == actual) return message;
        historyHave = actual;
        ShowHistoryRows(SelectedRevisions().Select(row => row.Version));
        PopulateHistoryChoices(version.DepotPath, HistoryLeft.SelectedItem as HistoryChoice, HistoryRight.SelectedItem as HistoryChoice);
        return message;
    }

    private sealed record HistoryOriginal(P4ChangelistAsset? Asset, string? Left, string? Right,
        string? LeftLabel, string? RightLabel, string Title, ComparisonFocus? Focus, bool CompareMissingSide, bool IsText);

    private sealed record HistoryChoice(string Label, P4HistoryRevision? Row = null,
                string? Local = null, bool Have = false, bool Head = false, string? Depot = null,
        P4AssetRevision? ExactVersion = null, bool Empty = false, bool? KnownText = null)
    {
        public override string ToString() => Label;
    }

    internal void ConfigureHistory(P4ChangelistSource source, string? workspace, P4WorkspaceConnection? connection,
        P4ChangelistAsset? original = null, bool preserveCurrentPair = false)
    {
        historySource = source;
        historyWorkspace = workspace;
        historyConnection = connection;
        HistoryToggle.IsVisible = true;
        if (original != null || preserveCurrentPair)
        {
            historyOriginal = new(original, leftPath, rightPath, leftVersion?.Display, rightVersion?.Display,
                SessionTitle, CaptureFocus(), original != null || leftVersion?.Missing == true || rightVersion?.Missing == true,
                original?.IsText ?? textRevisions);
            HistoryDepotInput.Text = original?.DepotPath;
            if (original == null)
                HistoryStatus.Text = Tr("diff.historyNeedDepot");
        }
        else
        {
            HistoryPanel.IsVisible = true;
            SetHistoryContent(false);
            HistoryStatus.Text = Tr("diff.historyUnchangedOk");
            Loaded += (_, _) => { if (HistoryPanel.IsVisible && historyPath == null) HistoryDepotInput.Focus(); };
        }
        UpdateHistoryControls();
    }

    private async void OnHistoryToggle(object? sender, RoutedEventArgs e)
    {
        FollowHistory.IsChecked = false;
        HistoryPanel.IsVisible = !HistoryPanel.IsVisible;
        if (HistoryPanel.IsVisible && historyPath == null && !string.IsNullOrWhiteSpace(HistoryDepotInput.Text))
            await ReadHistoryPathAsync();
        else if (HistoryPanel.IsVisible) P4ListMenu.FocusSelection(HistoryRows);
    }

    private async void OnHistoryPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != Avalonia.Input.KeyModifiers.None) return;
        if (e.Key == Key.Escape && historyPath != null)
        {
            e.Handled = true;
            HistoryDepotInput.Text = historyPath;
            UpdateHistoryControls();
            HistoryStatus.Text = Tr("diff.viewingPath", P4ChangelistSource.DisplayPath(historyPath));
            P4ListMenu.FocusSelection(HistoryRows);
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ReadHistoryPathAsync();
    }

    private async void OnReadHistory(object? sender, RoutedEventArgs e) => await ReadHistoryPathAsync();
    private async void OnMoreHistory(object? sender, RoutedEventArgs e) => await ReadHistoryPathAsync(more: true);

    private async void OnFollowRename(object? sender, RoutedEventArgs e)
    {
        if (!HistoryAddressCurrent || HistoryRows.SelectedItem is not P4HistoryRevision { MovedFrom: { } from } row ||
            historyRequest != null) return;
        HistoryDepotInput.Text = from.DepotPath;
        await ReadHistoryPathAsync(through: from.Revision, renamedTo: row);
    }

    private async void OnFollowNewName(object? sender, RoutedEventArgs e)
    {
        if (!HistoryAddressCurrent || SelectedRevisions() is not [{ CanFollowNewName: true } row]) return;
        await ReadHistoryPathAsync(renamedFrom: row);
    }

    private async Task ReadHistoryPathAsync(bool more = false, int? through = null, bool previousName = false,
        P4AssetRevision? focus = null, bool refresh = false, P4HistoryRevision? renamedTo = null,
        P4AssetRevision? secondFocus = null, string? refreshResult = null, P4HistoryRevision? renamedFrom = null)
    {
        if (historySource == null || historyRequest != null || busy || disposed) return;
        var path = more ? historyPath : HistoryDepotInput.Text?.Trim();
        if (!more && !refresh && !previousName && through == null && focus == null && path != null &&
            path.LastIndexOf('#') is >= 0 and var hash)
        {
            if (!TryHistoryNumber(path[hash..], out var revision))
            {
                HistoryStatus.Text = Tr("diff.revisionMustBePositive");
                return;
            }
            path = hash == 0 ? historyPath : path[..hash];
            if (path != null) focus = new(path, revision);
        }
        if (path == null || !P4ChangelistSource.IsHistoryPath(path))
        {
            HistoryStatus.Text = Tr("diff.needSingleDepotPath");
            return;
        }
        if (more && historyCursor == null) return;

        using var request = BeginHistoryRequest(Tr("diff.readingHistory"));
        try
        {
            if (historyWorkspace == null)
            {
                var workspace = await historySource.ReadDefaultWorkspaceAsync(request.Token)
                    ?? throw new IOException(Tr("diff.noDefaultWorkspace"));
                historyWorkspace = workspace.Root;
                historyConnection = workspace.Connection;
            }
            var note = "";
            if (previousName)
            {
                var from = await historySource.ReadPreviousNameAsync(historyWorkspace, historyConnection, path, request.Token);
                if (disposed || request.IsCancellationRequested) return;
                if (from == null) note = Tr("diff.noRenameRecord");
                else
                {
                    note = Tr("diff.renamedFrom", Path.GetFileName(path), from.Spec);
                    HistoryDepotInput.Text = path = from.DepotPath;
                    through = from.Revision;
                }
            }
            if (renamedFrom != null)
            {
                var live = renamedFrom.RenameSource;
                var liveRow = historyRows.FirstOrDefault(r => r.Version == live) ??
                    await historySource.ReadHistoryRevisionAsync(historyWorkspace, historyConnection, live, request.Token);
                if (disposed || request.IsCancellationRequested) return;
                focus = liveRow.MovedInto ?? throw new IOException(Tr("diff.renameTargetAmbiguous"));
                path = focus.DepotPath;
                note = Tr("diff.locatedAfterRename", P4ChangelistSource.DisplayPath(focus.Spec));
            }
            var have = ReadHistoryHaveAsync(path, request.Token);
            var count = P4ChangelistSource.HistoryPageSize;
            if (refresh && historyPath == path)
                count = Math.Max(count, historyRows.Count(r => historyCursor == null || r.Version.Revision > historyCursor));
            var read = historySource.ReadHistoryAsync(historyWorkspace, historyConnection, path,
                more ? historyCursor : through, request.Token, count);
            await Task.WhenAll(have, read);
            var page = await read;
            if (disposed || request.IsCancellationRequested) return;
            if (through.HasValue && page.Revisions.FirstOrDefault()?.Version.Revision != through)
                throw new IOException(Tr("diff.preRenameRevisionMissing", path, through));
            var samePath = StringComparer.Ordinal.Equals(historyPath, path);
            var previous = samePath ? SelectedRevisions().Select(row => row.Version).ToArray() : [];
            if (focus?.DepotPath == path && !previousName)
                previous = secondFocus == null ? [focus] : [focus, secondFocus];
            if (previous.Length == 0 && historyOriginal?.Asset?.Right is { ShelvedChange: 0 } changeRight &&
                changeRight.DepotPath == path) previous = [changeRight];
            // An old submitted CL can be thousands of versions behind Head. Keep it
            // visible alongside the newest page without downloading every intervening revision.
            var pinned = new List<P4HistoryRevision>();
            if (more)
                pinned.AddRange(historyRows.Where(r => r.Version.Revision <= page.NextRevision));
            else if (previous.Length <= 2)
                foreach (var pin in previous.Where(p => p.Revision <= page.NextRevision).OrderByDescending(p => p.Revision))
                    pinned.Add(await historySource.ReadHistoryRevisionAsync(historyWorkspace, historyConnection, pin, request.Token));
            if (disposed || request.IsCancellationRequested) return;
            if (!previousName && focus?.DepotPath == path &&
                previous.FirstOrDefault(p => !page.Revisions.Concat(pinned).Any(r => r.Version == p)) is { } missing)
                throw new IOException(Tr("diff.revisionNotFound", missing.Spec));
            if (renamedFrom != null)
            {
                var target = page.Revisions.Concat(pinned).Single(r => r.Version == focus);
                if (target.Action != "move/add" || target.MovedFrom != renamedFrom.RenameSource ||
                    renamedFrom.Action == "move/delete" && target.Change != renamedFrom.Change)
                    throw new IOException(Tr("diff.renameMismatch"));
            }
            if (!samePath) pinnedHistorySide = null;
            var leftChoice = samePath ? HistoryLeft.SelectedItem as HistoryChoice : null;
            var rightChoice = samePath ? HistoryRight.SelectedItem as HistoryChoice : null;
            if (renamedTo != null && page.Revisions.FirstOrDefault() is { } old)
            {
                leftChoice = RowChoice(old, path);
                rightChoice = RowChoice(renamedTo, path);
            }
            if (!samePath && (historyPath != null || historyOriginal?.Asset is { } original && original.DepotPath != path))
            {
                // An earlier file's preview and pair must never appear under a newly queried path.
                historyHidOriginal = historyOriginal != null;
                summaryHadImage = summaryHadContent = false;
                ClearHistoryImages();
                SetHistoryContent(false);
            }
            if (!more) historyRows.Clear();
            else historyRows.RemoveAll(r => r.Version.Revision <= historyCursor);
            historyRows.AddRange(page.Revisions);
            historyRows.AddRange(pinned);
            historyHave = await have;
            if (!more) historyHead = through == null ? page.Revisions.FirstOrDefault()?.Version.Revision : null;
            historyCursor = page.NextRevision;
            historyPath = path;
            HistoryDepotInput.Text = path;
            HistoryPathChanged?.Invoke(path);
            if (!samePath || focus != null) HistoryFilter.Clear();
            ShowHistoryRows(previous, refreshResult);

            PopulateHistoryChoices(path, leftChoice, rightChoice);
            if (renamedTo == null && focus != null && !previousName) AlignHistoryPair();
            if (note.Length > 0) HistoryStatus.Text = note + HistoryStatus.Text;
            focusHistoryAfterRead = HistoryRows.SelectedItem != null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed) HistoryStatus.Text = refreshResult == null ? error.GetBaseException().Message :
                Tr("diff.refreshHistoryFailed", refreshResult, error.GetBaseException().Message);
        }
        finally { FinishHistoryRequest(); }
    }

    private void PopulateHistoryChoices(string path, HistoryChoice? leftChoice, HistoryChoice? rightChoice)
    {
        var available = new List<HistoryChoice>
        {
            new(historyHead is int head ? Tr("diff.headLatest", head) : Tr("diff.headServer"), Head: true, Depot: path),
            new(historyHave is int have ? Tr("diff.haveSynced", have) : Tr("diff.haveMissing"), Have: true, Depot: path),
            new(Tr("diff.localDisk"), Local: path),
        };
        available.AddRange(historyRows.Select(row => RowChoice(row, path)));
        if (historyRows is [{ Version.Revision: 1 }]) available.Add(new(Tr("diff.noSuchRevision"), Empty: true));
        if (historyOriginal?.Asset is { } original && original.DepotPath == path)
        {
            available.Add(OriginalChoice(original, leftSide: true));
            available.Add(OriginalChoice(original, leftSide: false));
        }
        HistoryChoice Keep(HistoryChoice choice)
        {
            if (choice.Depot == path && choice.Head) return available[0];
            if (choice.Depot == path && choice.Have) return available[1];
            if (choice.Local == path && choice.KnownText == null) return available[2];
            if (choice.Row is { } row)
            {
                var same = available.FirstOrDefault(c => c.Row?.Version == row.Version);
                if (same != null) return same;
                choice = RowChoice(row, path);
            }
            if (!available.Contains(choice)) available.Add(choice);
            return choice;
        }

        var left = Keep(leftChoice ?? DefaultLeftChoice(path, available));
        var right = Keep(rightChoice ?? DefaultRightChoice(path, available));
        HistoryLeft.ItemsSource = HistoryRight.ItemsSource = available;
        HistoryLeft.SelectedItem = left;
        HistoryRight.SelectedItem = right;
    }

    private HistoryChoice DefaultLeftChoice(string path, List<HistoryChoice> available)
    {
        if (historyOriginal?.Asset is { } original && original.DepotPath == path) return OriginalChoice(original, leftSide: true);
        return historyRows.Count >= 2 ? RowChoice(historyRows[1], path) : available.FirstOrDefault(c => c.Empty) ?? available[1];
    }

    private HistoryChoice DefaultRightChoice(string path, List<HistoryChoice> available)
    {
        return historyOriginal?.Asset is { } original && original.DepotPath == path
            ? OriginalChoice(original, leftSide: false) : available[0];
    }

    private static HistoryChoice OriginalChoice(P4ChangelistAsset asset, bool leftSide)
    {
        var name = leftSide ? Tr("diff.originalLeft") : Tr("diff.originalRight");
        if ((leftSide ? asset.Left : asset.Right) is { } revision)
            return new($"{name} · {revision.Spec}", ExactVersion: revision, KnownText: asset.IsText);
        if (!leftSide && asset.UsesLocalRight)
            return new($"{name} · Local", Local: asset.DepotPath, KnownText: asset.IsText);
        return new(Tr("diff.namedNoRevision", name), Empty: true);
    }

    private static HistoryChoice RowChoice(P4HistoryRevision revision, string path) =>
        new($"{revision.Caption} · {revision.ActionLabel} · {revision.Version.DepotPath[(revision.Version.DepotPath.LastIndexOf('/') + 1)..]}"
            + (revision.Version.DepotPath == path ? "" : Tr("diff.otherPath")), revision);

    bool summaryHadImage, summaryHadContent;

    private void ToggleHistorySummary()
    {
        if (disposed) return;
        var show = FollowHistory.IsChecked == true;
        HistoryPair.IsVisible = HistoryCompareActions.IsVisible = SetHistoryLeft.IsVisible = SetHistoryRight.IsVisible = !show;
        HistorySplitter.IsVisible = HistorySummary.IsVisible = show;
        var rows = HistoryListArea.RowDefinitions;
        rows[0].Height = GridLength.Star;
        rows[0].MinHeight = show ? 70 : 0;
        rows[1].Height = new(show ? 5 : 0);
        rows[2].MinHeight = show ? 86 : 0;
        rows[2].Height = show ? new GridLength(1.3, GridUnitType.Star) : new(0);
        if (show)
        {
            summaryHadImage = HistoryImages.IsVisible;
            summaryHadContent = HeaderBorder.IsVisible;
            HistoryImages.IsVisible = false;
            SetHistoryContent(false);
            FollowHistorySelection();
        }
        else
        {
            HistorySummary.Reset();
            HistoryImages.IsVisible = summaryHadImage;
            SetHistoryContent(summaryHadContent);
        }
        P4ListMenu.FocusSelection(HistoryRows);
    }

    private void FollowHistorySelection()
    {
        if (disposed || !HistorySummary.IsVisible || historySource == null || historyWorkspace == null) return;
        if (historyRequest != null)
        {
            HistorySummary.Reset(Tr("diff.readingRevision"));
            return;
        }
        var rows = SelectedRevisions();
        if (rows is [var earlier, var later])
            HistorySummary.ShowVersions(historySource, historyWorkspace, historyConnection, later, earlier);
        else if (rows is [var one])
            HistorySummary.ShowVersions(historySource, historyWorkspace, historyConnection, one);
        else HistorySummary.Reset(Tr("diff.pickRevisionHint"));
    }

    private void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (historyRequest == null && !aligningHistoryPair)
        {
            if (sender == HistoryRows) AlignHistoryPair();
            else if (sender is ComboBox side) pinnedHistorySide = side;
        }
        UpdateHistoryControls();
        if (sender == HistoryRows) FollowHistorySelection();
    }
    private void OnSetHistoryLeft(object? sender, RoutedEventArgs e) => SetSelectedHistorySide(HistoryLeft);
    private void OnSetHistoryRight(object? sender, RoutedEventArgs e) => SetSelectedHistorySide(HistoryRight);

    private void SetSelectedHistorySide(ComboBox side)
    {
        if (historyPath == null || HistoryRows.SelectedItem is not P4HistoryRevision row || side.ItemsSource == null) return;
        FollowHistory.IsChecked = false;
        pinnedHistorySide = side;
        side.SelectedItem = side.ItemsSource.Cast<HistoryChoice>().FirstOrDefault(choice => choice.Row?.Version == row.Version);
    }

    private async void OnApplyHistoryPair(object? sender, RoutedEventArgs e)
    {
        if (HistoryLeft.SelectedItem is HistoryChoice leftChoice && HistoryRight.SelectedItem is HistoryChoice rightChoice)
            await ShowHistoryComparisonAsync(leftChoice, rightChoice);
    }

    private async void OnCompareToHead(object? sender, RoutedEventArgs e)
    {
        if (HistoryRows.SelectedItem is P4HistoryRevision row && historyPath is { } path)
            await ShowHistoryComparisonAsync(RowChoice(row, path), new("Head", Head: true, Depot: path));
    }

    private async void OnCompareToLocal(object? sender, RoutedEventArgs e)
    {
        if (HistoryRows.SelectedItem is P4HistoryRevision row && historyPath is { } path)
            await ShowHistoryComparisonAsync(RowChoice(row, path), new(Tr("common.local"), Local: path));
    }

    private async void OnCompareToPrevious(object? sender, RoutedEventArgs e)
    {
        if (!CompareToPrevious.IsEnabled || historyPath is not { } path) return;
        var rows = SelectedRevisions();
        if (rows is [var earlier, var later])
            await ShowHistoryComparisonAsync(RowChoice(earlier, path), RowChoice(later, path));
        else if (rows is [var row])
            await ShowHistoryComparisonAsync(RowChoice(row, path), null, comparePrevious: true);
    }

    private async void OnInspectHistory(object? sender, RoutedEventArgs e)
    {
        if (HistoryRows.SelectedItem is P4HistoryRevision row && historyPath is { } path)
            await ShowHistoryComparisonAsync(RowChoice(row, path), null);
    }

    private async Task ShowHistoryComparisonAsync(HistoryChoice leftChoice, HistoryChoice? rightChoice,
        bool comparePrevious = false, bool compareNext = false)
    {
        if (historySource == null || historyWorkspace == null || historyRequest != null || busy || disposed ||
            !HistoryAddressCurrent || historyPath is not { } path) return;
        FollowHistory.IsChecked = false;
        using var request = BeginHistoryRequest(Tr("diff.readingSelected"));
        var token = request.Token;
        P4StagedAssetPair? files = null;
        try
        {
            var leftRow = await ResolveHistoryChoiceAsync(leftChoice, token);
            var rightRow = rightChoice == null ? null : leftChoice == rightChoice ? leftRow : await ResolveHistoryChoiceAsync(rightChoice, token);
            var leftInput = ToVersionInput(leftChoice, leftRow);
            var rightInput = rightChoice == null ? null : ToVersionInput(rightChoice, rightRow);
            if (comparePrevious && leftRow is { } selectedRow)
            {
                (rightInput, rightRow) = (leftInput, selectedRow);
                var previous = selectedRow.MovedFrom ??
                    (selectedRow.Version.Revision > 1 && selectedRow.Action is not ("add" or "branch" or "move/add")
                        ? selectedRow.Version with { Revision = selectedRow.Version.Revision - 1 } : null);
                leftRow = previous == null ? null : await ReadExactHistoryAsync(previous, token);
                leftInput = leftRow == null ? new(Tr("diff.noSuchRevision")) : ToVersionInput(RowChoice(leftRow, leftRow.Version.DepotPath), leftRow);
            }
            else if (compareNext && leftRow is { } current)
            {
                var next = current.Version with { Revision = checked(current.Version.Revision + 1) };
                rightRow = historyRows.FirstOrDefault(r => r.Version == next) ?? await ReadExactHistoryAsync(next, token);
                rightChoice = RowChoice(rightRow, path);
                rightInput = ToVersionInput(rightChoice, rightRow);
            }

            if (leftInput.IsImage || rightInput?.IsImage == true)
            {
                using var images = await historySource.StageHistoryAsync(historyWorkspace, historyConnection,
                    leftInput, rightInput, false, token);
                await ShowHistoryImagesAsync(images.LeftPath, images.RightPath, leftInput.Label, rightInput?.Label, token,
                    singleRevision: rightInput == null ? leftInput.Revision : null);
                SelectComparedVersions();
                return;
            }

            void SelectComparedVersions()
            {
                if (rightInput == null) return;
                var first = comparePrevious
                    ? leftRow == null ? new HistoryChoice(Tr("diff.noSuchRevision"), Empty: true) : RowChoice(leftRow, path)
                    : leftChoice;
                PopulateHistoryChoices(path, first, comparePrevious ? leftChoice : rightChoice);
            }
            var leftIsText = HistoryInputIsText(leftInput, leftRow, comparePrevious ? null : leftChoice.KnownText);
            var rightIsText = rightInput == null ? null : HistoryInputIsText(rightInput, rightRow, rightChoice?.KnownText);
            if (leftIsText != null && rightIsText != null && leftIsText != rightIsText)
                throw new IOException(Tr("diff.mixedTextAsset"));
            var isText = leftIsText ?? rightIsText ?? false;
            var isSingle = rightInput == null;
            if (isSingle && leftInput.IsAbsent)
                throw new IOException(Tr("diff.revisionDeleted", leftInput.Label));

            var focus = CaptureFocus();
            if (historyFiles == null && historyOriginal is { } original)
                historyOriginal = original with { Focus = focus };
            files = await historySource.StageHistoryAsync(historyWorkspace, historyConnection,
                leftInput, rightInput, isText, token);
            token.ThrowIfCancellationRequested();
            if (!fixedRevisions)
            {
                LockRevisionInputs();
                temporarilyLockedInputs = true;
            }
            var titleInput = rightInput?.Revision?.DepotPath ?? rightRow?.Version.DepotPath ?? rightInput?.LocalDepotPath ??
                leftInput.Revision?.DepotPath ?? leftRow?.Version.DepotPath ?? leftInput.LocalDepotPath ?? historyPath;
            ClearHistoryImages();
            SetHistoryContent(true);
            await OpenFilesAsync(files.LeftPath, isSingle ? files.LeftPath : files.RightPath,
                leftInput.Label, isSingle ? leftInput.Label : rightInput?.Label,
                title: titleInput == null ? null : Path.GetFileName(titleInput), compareMissingSide: !isSingle,
                isText: isText, cancellationToken: token, inspect: isSingle);
            token.ThrowIfCancellationRequested();
            historyFiles?.Dispose();
            historyFiles = files;
            files = null;
            SelectComparedVersions();
            RestoreFocus(focus);
            var displayLoaded = isText ? TextDocument != null : result != null;
            HistoryStatus.Text = !displayLoaded ? Tr("diff.revisionParseFailed")
                : isSingle ? Tr("diff.viewingLabel", leftInput.Label) : Tr("diff.comparingLabels", leftInput.Label, rightInput?.Label);
            if (CompactHistory || displayLoaded && isSingle) HistoryPanel.IsVisible = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed) HistoryStatus.Text = error.GetBaseException().Message;
        }
        finally
        {
            files?.Dispose();
            FinishHistoryRequest();
            if (!disposed && !HistoryPanel.IsVisible)
            {
                if (HistoryImages.IsVisible) ToggleImageHistory.Focus();
                else HistoryToggle.Focus();
            }
        }
    }

    private bool CompactHistory => Bounds.Height > 0 && Bounds.Height <
        (Bounds.Width < 630 ? 635 : 585) + (HistoryExtraActions.IsVisible ? 76 : 0);

    private void SetHistoryContent(bool visible)
    {
        HeaderBorder.IsVisible = visible;
        LayoutHistory();
    }

    private void LayoutHistory()
    {
        if (disposed || GraphHost.IsVisible) return;
        // A short view can fit either the list or a readable diff. Keep the header as the way back.
        var listOnly = HistoryPanel.IsVisible && (CompactHistory || !HeaderBorder.IsVisible && !HistoryImages.IsVisible);
        ComparisonToolbar.IsVisible = ComparisonContent.IsVisible = ComparisonFooter.IsVisible =
            HeaderBorder.IsVisible && !listOnly;
        HistoryToggle.Content = listOnly && HeaderBorder.IsVisible ? Tr("diff.backToDiff") : Tr("diff.revisionHistory");
        ImagePair.IsVisible = !listOnly;
        RootGrid.RowDefinitions[1].Height = listOnly ? GridLength.Star : GridLength.Auto;
        RootGrid.RowDefinitions[3].Height = listOnly ? GridLength.Auto : GridLength.Star;
        HistoryRows.Height = listOnly ? double.NaN : 145;
    }

    private async Task ShowHistoryImagesAsync(string? first, string? second, string before, string? after, CancellationToken token,
        bool initial = false, P4AssetRevision? singleRevision = null)
    {
        static Bitmap? Decode(string? path)
        {
            if (path == null) return null;
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 1280);
        }
        Bitmap? leftImage = null, rightImage = null;
        try
        {
            leftImage = await Task.Run(() => Decode(first), token);
            rightImage = await Task.Run(() => Decode(second), token);
            token.ThrowIfCancellationRequested();
            ClearHistoryImages();
            BeforeImage.Source = leftImage;
            AfterImage.Source = rightImage;
            leftImage = rightImage = null;
            BeforeCaption.Text = P4ChangelistSource.DisplayPath(Path.GetFileName(before));
            AfterCaption.Text = after == null ? null : P4ChangelistSource.DisplayPath(Path.GetFileName(after));
            ToolTip.SetTip(BeforeCaption, before);
            ToolTip.SetTip(AfterCaption, after);
            ImagePair.ColumnDefinitions[0].Width = first == null ? new(0) : new GridLength(1, GridUnitType.Star);
            ImagePair.ColumnDefinitions[1].Width = second == null ? new(0) : new GridLength(1, GridUnitType.Star);
            HistoryImages.IsVisible = true;
            if (first != null && singleRevision is { ShelvedChange: 0, Revision: > 0 })
            {
                displayedImage = singleRevision;
                GetDisplayedImage.Content = Tr("common.getRevisionNumber", singleRevision.Revision);
            }
            SetHistoryContent(false);
            SetImageHistory(!initial && after != null && !CompactHistory);
            HistoryStatus.Text = after == null ? Tr("diff.viewingImage") : Tr("diff.comparingTwo");
        }
        finally
        {
            leftImage?.Dispose();
            rightImage?.Dispose();
        }
    }

    private async void OnToggleImageHistory(object? sender, RoutedEventArgs e)
    {
        SetImageHistory(!HistoryPanel.IsVisible);
        if (HistoryPanel.IsVisible && historyPath == null && !string.IsNullOrWhiteSpace(HistoryDepotInput.Text))
            await ReadHistoryPathAsync();
    }

    private void SetImageHistory(bool show)
    {
        HistoryPanel.IsVisible = show;
        ImageStatus.IsVisible = !show && displayedImage != null;
        GetDisplayedImage.IsVisible = !show && displayedImage != null && GetRevision != null;
        ToggleImageHistory.Content = show ? Tr("diff.enlargePreview") : Tr("diff.expandHistory");
    }

    private void ClearHistoryImages()
    {
        displayedImage = null;
        GetDisplayedImage.IsVisible = ImageStatus.IsVisible = false;
        HistoryImages.IsVisible = false;
        (BeforeImage.Source as Bitmap)?.Dispose();
        (AfterImage.Source as Bitmap)?.Dispose();
        BeforeImage.Source = AfterImage.Source = null;
    }

    private async Task<P4HistoryRevision?> ResolveHistoryChoiceAsync(HistoryChoice choice, CancellationToken token)
    {
        if (choice.Row != null) return choice.Row;
        if (choice.Local != null || choice.Empty || choice.ExactVersion != null) return null;
        if (choice.Depot is not { } path || historySource == null || historyWorkspace == null)
            throw new InvalidOperationException(Tr("diff.selectRevisionFirst"));
        if (choice.Head)
        {
            return await historySource.ReadHeadRevisionAsync(historyWorkspace, historyConnection, path, token);

        }
        if (!choice.Have) throw new InvalidOperationException(Tr("diff.cannotResolveRevision"));
        var revision = await historySource.ReadHaveRevisionAsync(historyWorkspace, historyConnection, path, token)
            ?? throw new IOException(Tr("diff.noHaveRevision"));
        return await ReadExactHistoryAsync(new(path, revision), token);
    }

    private Task<P4HistoryRevision> ReadExactHistoryAsync(P4AssetRevision version, CancellationToken token) =>
        historySource!.ReadHistoryRevisionAsync(historyWorkspace!, historyConnection, version, token);

    private static P4VersionInput ToVersionInput(HistoryChoice choice, P4HistoryRevision? row)
    {
        if (choice.Local is { } local) return new(local + DiffInteraction.LocalSuffix, LocalDepotPath: local);
        if (choice.ExactVersion is { } version) return new(version.Spec, Revision: version);
        if (choice.Empty) return new(Tr("diff.noSuchRevision"));
        if (row == null) throw new InvalidOperationException(Tr("diff.cannotResolveRevision"));
        if (row.IsPurged) throw new IOException(Tr("diff.revisionPurged", row.Version.Spec));
        return row.IsAbsent ? new(Tr("diff.deletedSpec", row.Version.Spec)) : new(row.Version.Spec, Revision: row.Version);
    }

    private bool? HistoryInputIsText(P4VersionInput input, P4HistoryRevision? row, bool? knownType)
    {
        if (input.IsAbsent) return null;
        if (knownType.HasValue) return knownType;
        if (row != null) return P4ChangelistSource.HistoryIsText(row);
        if (historyOriginal?.Asset is { } original && input.LocalDepotPath == original.DepotPath)
            return original.IsText;
        var latest = historyRows.FirstOrDefault(item => item.Version.DepotPath == input.LocalDepotPath)
            ?? throw new IOException(Tr("diff.queryDepotHistoryFirst"));
        return P4ChangelistSource.HistoryIsText(latest);
    }

    internal async Task RestoreExternalPairAsync(string left, string right)
    {
        if (CanRestoreHistory)
            await RestoreHistoryOriginalAsync();
        else
            await OpenFilesAsync(left, right, compareMissingSide: true);
    }

    private async void OnRestoreHistory(object? sender, RoutedEventArgs e) => await RestoreHistoryOriginalAsync();

    internal async Task ShowOriginalComparisonAsync()
    {
        if (historyRequest != null || disposed) return;
        FollowHistory.IsChecked = false;
        if (CanRestoreHistory) await RestoreHistoryOriginalAsync();
        else HistoryPanel.IsVisible = false;
    }

    private async Task RestoreHistoryOriginalAsync()
    {
        if (historyOriginal is not { } original || !CanRestoreHistory || historyRequest != null || busy || disposed) return;
        FollowHistory.IsChecked = false;
        using var request = BeginHistoryRequest(Tr("diff.restoringOriginal"));
        try
        {
            ClearHistoryImages();
            SetHistoryContent(true);
            if (temporarilyLockedInputs)
            {
                fixedRevisions = false;
                temporarilyLockedInputs = false;
                RevisionHeader.IsVisible = false;
                ComparePaths.IsVisible = Swap.IsVisible = true;
                LeftPathPane.IsVisible = RightPathPane.IsVisible = true;
                LeftPathInput.IsVisible = RightPathInput.IsVisible = OpenLeft.IsVisible = OpenRight.IsVisible = true;
            }
            await OpenFilesAsync(original.Left, original.Right, original.LeftLabel, original.RightLabel, original.Title,
                compareMissingSide: original.CompareMissingSide, isText: original.IsText, cancellationToken: request.Token,
                workingRight: original.Asset is { UsesLocalRight: true } && original.Asset.Left?.ShelvedChange is not > 0,
                image: original.Asset?.IsImage == true);
            if (disposed || request.IsCancellationRequested) return;
            historyFiles?.Dispose();
            historyFiles = null;
            if (historyHidOriginal && historyPath != original.Asset?.DepotPath)
            {
                // Reopening the history panel must query the original file, not
                // expose actions for the other path under the restored preview.
                historyPath = null;
                historyCursor = historyHead = historyHave = null;
                historyRows.Clear();
                pinnedHistorySide = null;
                HistoryRows.ItemsSource = HistoryLeft.ItemsSource = HistoryRight.ItemsSource = null;
                HistoryFilter.Clear();
                HistoryDepotInput.Text = original.Asset?.DepotPath;
                HistoryPathChanged?.Invoke(original.Asset?.DepotPath);
            }
            historyHidOriginal = false;
            RestoreFocus(original.Focus);
            HistoryStatus.Text = Tr("diff.restoredOriginal");
            HistoryPanel.IsVisible = false;
        }
        finally { FinishHistoryRequest(); }
    }

    private bool focusHistoryAfterRead;
    private IInputElement? focusAtHistoryRequest;

    private CancellationTokenSource BeginHistoryRequest(string message)
    {
        focusHistoryAfterRead = HistoryRows.IsKeyboardFocusWithin;
        historyRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        HistoryStatus.Text = message;
        UpdateHistoryControls();
        FollowHistorySelection();
        focusAtHistoryRequest = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return historyRequest;
    }

    private void FinishHistoryRequest()
    {
        historyRequest = null;
        if (disposed) return;
        UpdateHistoryControls();
        FollowHistorySelection();
        // Keep focus where the user moved it while waiting for filelog.
        var current = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focusHistoryAfterRead && HistoryRows.IsEffectivelyVisible && HistoryRows.IsEnabled &&
            (current == null || ReferenceEquals(current, focusAtHistoryRequest)))
            P4ListMenu.FocusSelection(HistoryRows);
        focusAtHistoryRequest = null;
    }

    private void UpdateHistoryControls()
    {
        if (historySource == null) return;
        var idle = historyRequest == null;
        var ready = idle && HistoryAddressCurrent;
        var selection = HistoryRows.SelectedItems;
        var row = selection?.Count == 1 ? selection[0] as P4HistoryRevision : null;
        ReadHistory.IsEnabled = HistoryDepotInput.IsEnabled = idle;
        HistoryRows.IsEnabled = HistoryLeft.IsEnabled = HistoryRight.IsEnabled = ready;
        HistoryFilter.IsEnabled = FollowHistory.IsEnabled = JumpHistory.IsEnabled = ready;
        ApplyHistoryPair.IsEnabled = ready && HistoryLeft.SelectedItem != null && HistoryRight.SelectedItem != null;
        SetHistoryLeft.IsEnabled = SetHistoryRight.IsEnabled = ready && row != null;
        CompareToHead.IsEnabled = CompareToLocal.IsEnabled = ready && row is { IsPurged: false };
        CompareToHave.IsEnabled = CompareToLocal.IsEnabled && historyHave.HasValue;
        CompareToNext.IsEnabled = CompareToLocal.IsEnabled &&
            row!.Version.Revision < (historyHead ?? historyRows.FirstOrDefault()?.Version.Revision);
        CompareHistoryEnds.IsVisible = selection?.Count > 2;
        CompareToPrevious.IsVisible = !CompareHistoryEnds.IsVisible;
        CompareHistoryEnds.IsEnabled = false;
        if (CompareHistoryEnds.IsVisible && SelectedRevisions() is [var oldest, _, .., var newest])
        {
            CompareHistoryEnds.Content = Tr("diff.diffEnds", oldest.Version.Revision, newest.Version.Revision);
            CompareHistoryEnds.IsEnabled = ready && !oldest.IsPurged && !newest.IsPurged;
        }
        CompareToPrevious.Content = selection?.Count == 2 && SelectedRevisions() is [var first, var last]
            ? Tr("common.diffRange", first.Version.Revision, last.Version.Revision) : Tr("common.diffWithPrevious");
        CompareToPrevious.IsEnabled = ready && selection?.Count is 1 or 2 &&
            selection.OfType<P4HistoryRevision>().All(r => !r.IsPurged);
        InspectHistory.IsEnabled = ready && row is { IsAbsent: false, IsPurged: false };
        // The manual comparison pair can differ from the highlighted revision.
        GetSelectedRevision.Content = row == null ? Tr("common.getThisRevision") : Tr("common.getRevisionNumber", row.Version.Revision);
        ShowChange.Content = row == null ? Tr("common.viewChangelist") : Tr("common.viewChange", row.Change);
        UndoSelected.Content = row == null ? Tr("diff.undoThisRevision") : Tr("diff.undoRevision", row.Version.Revision);
        RestoreSelected.Content = row == null ? Tr("diff.fixWithThis") : Tr("diff.fixWithRevision", row.Version.Revision);
        GetSelectedRevision.IsVisible = GetRevision != null;
        GetSelectedRevision.IsEnabled = InspectHistory.IsEnabled;
        GetLatestHistory.IsVisible = GetLatest != null;
        GetLatestHistory.IsEnabled = ready && selection?.Count > 0;
        GetDisplayedImage.IsEnabled = idle && (historyPath == null || HistoryAddressCurrent && displayedImage?.DepotPath == historyPath);
        ShowChange.IsVisible = ViewSubmission != null;
        ShowChange.IsEnabled = ready && row != null;
        UndoSelected.IsVisible = RestoreSelected.IsVisible = UndoRevision != null;
        UndoSelected.IsEnabled = InspectHistory.IsEnabled && row!.Action != "move/add";
        RestoreSelected.IsEnabled = InspectHistory.IsEnabled && row is { IsHead: false } && historyHead > row.Version.Revision;
        ShowTimeline.IsEnabled = ready && row is { IsPurged: false } && P4ChangelistSource.CanDiffSubmitted(row);
        ShowTimeline.Content = row != null && P4ChangelistSource.HasPictureHistory(row.Version.DepotPath)
            ? Tr("common.imageTimeline") : Tr("diff.timelineAuthors");
        MoreHistory.IsVisible = historyCursor != null;
        MoreHistory.IsEnabled = ready;
        RestoreHistory.IsVisible = historyOriginal != null && CanRestoreHistory;
        RestoreHistory.IsEnabled = idle;
        FollowRename.IsVisible = row?.MovedFrom != null;
        FollowRename.IsEnabled = ready;
        FollowNewName.IsVisible = row?.CanFollowNewName == true;
        FollowNewName.IsEnabled = ready;
        HistoryExtraToggle.IsVisible = SetHistoryLeft.IsVisible || UndoSelected.IsVisible || FollowRename.IsVisible || FollowNewName.IsVisible;
    }
}
