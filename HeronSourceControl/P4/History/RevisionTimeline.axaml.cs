using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace HeronUAssetDiff;

internal sealed record TimelineResult(P4AssetRevision? File = null, int? Change = null, bool Fetch = false,
    HistoryStart Start = HistoryStart.List, P4AssetRevision? CompareWith = null);

public sealed partial class RevisionTimeline : Window
{
    P4ChangelistSource source = null!;
    string root = "", depot = "";
    P4WorkspaceConnection? connection;
    readonly CancellationTokenSource lifetime = new();
    int? have;
    bool IsPackage => P4ChangelistSource.IsUnrealPath(depot);
    P4HistoryRevision? current;
    bool saving;
    CancellationTokenSource? reading;
    IReadOnlyList<P4LineOrigin> lines = [];

    public RevisionTimeline()
    {
        InitializeComponent();
        PictureTiles.AddHandler(KeyDownEvent, OnPictureKeyDown, RoutingStrategies.Tunnel);
        P4PairDrag.Attach<ListBoxItem>(PictureTiles,
            (a, b) => PicturePair.From(a.Tag as P4HistoryRevision, b.Tag as P4HistoryRevision)?.Label,
            (_, _) => CompareSelectedPictures());
        P4ListMenu.Attach(PictureTiles, BuildPictureMenu);
        P4ListMenu.Attach(Lines, BuildLineMenu);
        AddHandler(KeyDownEvent, OnTimelineKey, RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            reading?.Cancel();
            ReleasePicture();
            ClearTiles();
        };
    }

    internal Task<TimelineResult?> OpenAsync(Window owner, P4ChangelistSource history, string workspace,
        P4WorkspaceConnection? context, P4HistoryRevision selected, int head, int? haveRevision, bool fetch, bool viewCL, bool pictures)
    {
        (source, root, connection, depot) = (history, workspace, context, selected.Version.DepotPath);
        have = haveRevision;
        FileName.Text = P4ChangelistSource.DisplayPath(depot);
        ToolTip.SetTip(FileName, depot);
        Revisions.Maximum = Math.Max(head, selected.Version.Revision);
        Revisions.Value = selected.Version.Revision;
        Fetch.IsVisible = fetch;
        ViewCL.IsVisible = viewCL;
        InspectAsset.IsVisible = IsPackage;
        CopyRevision.IsVisible = connection != null;
        SheetMode.IsVisible = P4ChangelistSource.HasPictureHistory(depot);
        SheetMode.IsChecked = pictures && SheetMode.IsVisible;
        Opened += (_, _) => ChangeMode();
        Revisions.ValueChanged += (_, _) => { if (SheetMode.IsChecked != true) _ = ReadAsync(); };
        return ShowDialog<TimelineResult?>(owner);
    }

    void SelectVersion(P4HistoryRevision? row)
    {
        current = row;
        UpdatePictureActions();
        ViewCL.IsEnabled = LocateRevision.IsEnabled = row != null;
        ViewCL.Content = row != null ? Tr("common.viewChange", row.Change) : Tr("common.viewChangelist");
        Fetch.Content = row != null ? Tr("common.getRevisionNumber", row.Version.Revision) : Tr("common.getThisRevision");
        var readable = row is { IsAbsent: false, IsPurged: false };
        CopyRevision.IsEnabled = readable && !saving;
        InspectAsset.IsEnabled = readable && row != null && P4ChangelistSource.IsSubmittedAsset(row);
        Fetch.IsEnabled = InspectAsset.IsEnabled;
        Caption.Text = row == null ? "" : Badge(row) + row.Label;
    }

    string Badge(P4HistoryRevision row) =>
        (row.Version.Revision == have ? Tr("history.syncedBadge") : "") +
        (row.Version.Revision == (int)Revisions.Maximum ? Tr("history.headBadge") : "");

    private async void OnReadFullThumbnail(object? sender, RoutedEventArgs e)
    {
        if (ReadFullThumbnail.IsVisible && current != null && current.Version.Revision == (int)Math.Round(Revisions.Value))
            await ReadAsync(fullPackage: true);
    }

    private async Task ReadAsync(bool fullPackage = false)
    {
        reading?.Cancel();
        using var request = new CancellationTokenSource();
        reading = request;
        var token = request.Token;
        var revision = (int)Math.Round(Revisions.Value);
        VersionLabel.Text = $"#{revision} / #{Revisions.Maximum:0}";
        Previous.IsEnabled = revision > 1;
        Next.IsEnabled = revision < Revisions.Maximum;
        SelectVersion(null);
        Fetch.Content = Tr("common.getRevisionNumber", revision);
        ReleasePicture();
        Picture.IsVisible = TextContent.IsVisible = ReadFullThumbnail.IsVisible = false;
        Lines.ItemsSource = null;
        lines = [];
        Status.Text = fullPackage ? Tr("history.downloadingPackage", revision) : Tr("history.readingRevision", revision);
        Detail.Text = Tr("history.readOnlyPreview");
        try
        {
            // Debounce scrubbing. A late decode must never replace a newer selection.
            await Task.Delay(135, token);
            var row = await source.ReadHistoryRevisionAsync(root, connection, new(depot, revision), token);
            token.ThrowIfCancellationRequested();
            SelectVersion(row);
            if (row.IsAbsent || row.IsPurged) { Status.Text = Tr("history.noReadableContent"); return; }
            if (SheetMode.IsVisible)
            {
                var image = await ReadPictureAsync(row, 1400, token, fullPackage);
                if (token.IsCancellationRequested) { image?.Dispose(); return; }
                if (image == null)
                {
                    Status.Text = Tr("history.noThumbnailInspect");
                    return;
                }
                Picture.Source = image;
                Picture.IsVisible = true;
            }
            else
            {
                var result = await P4ChangelistSource.LineOriginsAsync(root, connection, row, token);
                token.ThrowIfCancellationRequested();
                lines = result;
                TextContent.IsVisible = true;
                FilterLines();
            }
            Status.Text = "";
            Fetch.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (token.IsCancellationRequested) return;
            ReadFullThumbnail.IsVisible = IsPackage && !fullPackage && current != null && e is InvalidDataException;
            Status.Text = e.Message;
        }
        finally { if (reading == request) reading = null; }
    }

    private void ReleasePicture()
    {
        var old = Picture.Source as Bitmap;
        Picture.Source = null;
        old?.Dispose();
    }

    private void FilterLines()
    {
        var phrase = Find.Text?.Trim() ?? "";
        Lines.ItemsSource = phrase.Length == 0 ? lines : lines.Where(l =>
            l.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase) || l.User.Contains(phrase, StringComparison.OrdinalIgnoreCase)
            || l.Change.ToString().Contains(phrase, StringComparison.Ordinal)).ToArray();
        Detail.Text = Tr("history.lineCountHint", Lines.ItemCount, lines.Count);
    }

    private void OnSearch(object? sender, TextChangedEventArgs e) => FilterLines();
    private void OnSelect(object? sender, SelectionChangedEventArgs e)
    {
        var selected = Lines.SelectedItem as P4LineOrigin;
        ViewCL.Content = selected != null ? Tr("history.viewLineCl", selected.Change) :
            current != null ? Tr("common.viewChange", current.Change) : Tr("common.viewChangelist");
        if (selected != null) Detail.Text = Tr("history.lineDetail", selected.Number, selected.User, selected.Time, selected.Change);
    }

    private void BuildLineMenu(P4ListMenu menu)
    {
        if (Lines.SelectedItem is not P4LineOrigin line) return;
        if (ViewCL.IsVisible)
            menu.Add(Tr("history.viewLineSubmit", line.Change), () => OnChange(null, new()), Key.Enter, KeyModifiers.None);
        void Copy(string value) => _ = P4ListMenu.CopyAsync(this, value, message => Detail.Text = message);
        menu.Add(Tr("history.copyLine"), () => Copy(line.Text), Key.C);
        menu.Add(Tr("common.copyChangeNumber"), () => Copy(line.Change.ToString()), Key.C, P4ListMenu.CtrlShift);
        menu.Add(Tr("history.copyAuthor"), () => Copy(line.User));
    }

    private void OnTimelineKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || P4PairDrag.HandleKey(e)) return;
        if (e.Key == Key.Escape) Close();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F && TextContent.IsVisible)
        {
            Find.Focus();
            Find.SelectAll();
        }
        else if (Find.IsKeyboardFocusWithin) return;
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.S &&
            CopyRevision.IsVisible && CopyRevision.IsEnabled) OnSaveCopy(null, e);
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Enter &&
            InspectAsset.IsVisible && InspectAsset.IsEnabled) OnInspectAsset(null, e);
        else if (e.KeyModifiers == P4ListMenu.CtrlShift && e.Key == Key.D && PinPicture.IsVisible)
            OnPinPicture(null, e);
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D && pinnedPicture != null)
            CompareSelectedPictures();
        else if (SheetMode.IsChecked == true) return;
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Left && Previous.IsEnabled) Revisions.Value--;
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Right && Next.IsEnabled) Revisions.Value++;
        else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt) && e.Key == Key.G &&
            Fetch.IsVisible && Fetch.IsEnabled) OnFetch(null, e);
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D && current is { IsPurged: false })
            Close(new TimelineResult(current.Version, Start: HistoryStart.Previous));
        else return;
        e.Handled = true;
    }

    private async void OnSaveCopy(object? sender, RoutedEventArgs e)
    {
        if (connection == null || saving || current is not { IsAbsent: false, IsPurged: false } row) return;
        var token = lifetime.Token;
        saving = true;
        CopyRevision.IsEnabled = false;
        try
        {
            var result = await LocalFilesView.SaveHistoryCopyAsync(this, root, connection, row.Version, token);
            if (!token.IsCancellationRequested) Detail.Text = result ?? Tr("common.saveCancelled");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) Detail.Text = error.GetBaseException().Message; }
        finally
        {
            saving = false;
            if (!token.IsCancellationRequested) CopyRevision.IsEnabled = current is { IsAbsent: false, IsPurged: false };
        }
    }

    private void OnInspectAsset(object? sender, RoutedEventArgs e)
    {
        if (InspectAsset.IsEnabled && current != null) Close(new TimelineResult(current.Version, Start: HistoryStart.Inspect));
    }

    private void OnLocate(object? sender, RoutedEventArgs e)
    {
        if (current != null && LocateRevision.IsEnabled) Close(new TimelineResult(current.Version));
    }
    private void OnStep(object? sender, RoutedEventArgs e) => Revisions.Value += sender == Previous ? -1 : 1;
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
    private void OnChange(object? sender, RoutedEventArgs e)
    {
        if (current != null) Close(new TimelineResult(Change: (Lines.SelectedItem as P4LineOrigin)?.Change ?? current.Change));
    }
    private void OnFetch(object? sender, RoutedEventArgs e)
    {
        if (Fetch.IsVisible && Fetch.IsEnabled && current is { IsAbsent: false, IsPurged: false })
            Close(new TimelineResult(current.Version, Fetch: true));
    }
}

public sealed partial class DiffSessionView
{
    private async void OnTimeline(object? sender, RoutedEventArgs e) => await ShowTimelineAsync();

    private async Task ShowTimelineAsync(bool pictures = false)
    {
        if (historySource == null || historyWorkspace == null || historyRequest != null || disposed ||
            !ShowTimeline.IsEnabled || !HistoryAddressCurrent || SelectedRevisions() is not [var row] ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        TimelineResult? result;
        using var request = BeginHistoryRequest(Tr("history.openingTimeline"));
        try
        {
            var latest = await historySource.ReadHeadRevisionAsync(historyWorkspace, historyConnection, row.Version.DepotPath, request.Token);
            if (disposed || request.IsCancellationRequested) return;
            result = await new RevisionTimeline().OpenAsync(owner, historySource, historyWorkspace, historyConnection, row,
                latest.Version.Revision, historyHave, GetRevision != null, ViewSubmission != null, pictures);
            if (disposed) return;
            HistoryStatus.Text = Tr("history.previewClosed");
        }
        catch (Exception error)
        {
            if (!disposed) HistoryStatus.Text = error.GetBaseException().Message;
            return;
        }
        finally { FinishHistoryRequest(); }

        if (result?.Change is int cl) ViewSubmission?.Invoke(cl, row.Version.DepotPath);
        if (result?.File is not { } file || file.DepotPath != historyPath) return;
        if (result.CompareWith is { } other)
        {
            await CompareRevisionsAsync(file, other);
            return;
        }
        // A scrubbed or paged image may be far older than the row that opened the timeline.
        if (file != row.Version) await JumpToHistoryVersionAsync(file);
        if (disposed || !HistoryAddressCurrent || SelectedRevisions() is not [var selected] || selected.Version != file) return;
        if (result.Fetch && !selected.IsAbsent && !selected.IsPurged)
            await FetchHistoryWithProtectionAsync(file);
        else if (result.Start == HistoryStart.Inspect)
            await ShowHistoryComparisonAsync(RowChoice(selected, file.DepotPath), null);
        else if (result.Start == HistoryStart.Previous)
            await ShowHistoryComparisonAsync(RowChoice(selected, file.DepotPath), null, comparePrevious: true);
        else if (result.Start == HistoryStart.Local)
            await ShowHistoryComparisonAsync(RowChoice(selected, file.DepotPath), new(Tr("common.local"), Local: file.DepotPath));
    }
}
