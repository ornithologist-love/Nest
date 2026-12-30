using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

public sealed partial class RevisionTimeline
{
    const int Columns = 3;
    const int PageSize = Columns * 2;
    readonly Stack<int> newerPages = new();
    readonly SemaphoreSlim previewSlots = new(2, 2);
    int through;
    int? nextOlder;

    private async Task<Bitmap?> ReadPictureAsync(P4HistoryRevision row, int width, CancellationToken token, bool fullPackage = false)
    {
        await previewSlots.WaitAsync(token);
        try
        {
            if (IsPackage && !P4ChangelistSource.IsSubmittedAsset(row)) return null;
            if (IsPackage && !fullPackage)
            {
                var header = await source.ReadThumbnailHeaderAsync(root, connection, row.Version, token);
                return await Task.Run(() =>
                {
                    try
                    {
                        var thumbnail = AssetSnapshotReader.ReadThumbnail(header, token);
                        return AssetVisualSummary.DecodeThumbnail(thumbnail);
                    }
                    catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                    {
                        // The thumbnail table or its payload can be outside this bounded read.
                        throw new InvalidDataException(Tr("history.thumbnailHeaderFailed"), e);
                    }
                }, token);
            }
            using var pair = await source.StageHistoryAsync(root, connection, new(row.Caption, Revision: row.Version),
                null, false, token);
            return await Task.Run(() =>
            {
                if (IsPackage)
                    return AssetVisualSummary.DecodeThumbnail(AssetSnapshotReader.ReadThumbnail(pair.LeftPath!, token));
                using var stream = File.OpenRead(pair.LeftPath!);
                return Bitmap.DecodeToWidth(stream, width);
            }, token);
        }
        finally { previewSlots.Release(); }
    }

    private void OnSheetMode(object? sender, RoutedEventArgs e) => ChangeMode();

    void ChangeMode()
    {
        var sheet = SheetMode.IsChecked == true;
        SheetMode.Content = sheet ? Tr("history.viewLargeImage") : Tr("history.findByImage");
        TimelineNavigation.IsVisible = !sheet;
        PictureTiles.IsVisible = PageNavigation.IsVisible = sheet;
        if (!sheet)
        {
            ClearTiles();
            _ = ReadAsync();
            return;
        }
        var head = (int)Revisions.Maximum;
        var target = (int)Math.Round(Revisions.Value);
        var start = head - (head - target) / PageSize * PageSize;
        newerPages.Clear();
        _ = ReadPageAsync(start, target);
    }

    void ClearTiles()
    {
        foreach (var item in PictureTiles.Items.OfType<ListBoxItem>())
        {
            if (item.Content is not Grid panel) continue;
            foreach (var image in panel.Children.OfType<Image>())
            {
                var bitmap = image.Source as Bitmap;
                image.Source = null;
                bitmap?.Dispose();
            }
        }
        PictureTiles.Items.Clear();
    }

    async Task ReadPageAsync(int last, int? focus = null)
    {
        reading?.Cancel();
        using var request = reading = new CancellationTokenSource();
        var token = request.Token;
        SelectVersion(null);
        through = last;
        nextOlder = null;
        OlderPage.IsEnabled = NewerPage.IsEnabled = false;
        ClearTiles();
        ReleasePicture();
        Picture.IsVisible = TextContent.IsVisible = ReadFullThumbnail.IsVisible = false;
        PageNumbers.Text = Tr("history.readingBefore", last);
        Status.Text = Tr("history.readingImageHistory");
        try
        {
            var page = await source.ReadHistoryAsync(root, connection, depot, last, token, PageSize);
            token.ThrowIfCancellationRequested();
            if (page.Revisions.Count == 0) throw new IOException(Tr("history.noRevisionsOnPage"));
            nextOlder = page.NextRevision;
            NewerPage.IsEnabled = last < (int)Revisions.Maximum;
            OlderPage.IsEnabled = nextOlder != null;
            Status.Text = "";
            PageNumbers.Text = Tr("history.pageRange", page.Revisions[0].Version.Revision, page.Revisions[^1].Version.Revision, (int)Revisions.Maximum);
            var pending = new List<Task>();
            foreach (var row in page.Revisions)
            {
                var image = new Image { Stretch = Stretch.Uniform };
                var state = new TextBlock
                {
                    Text = row.IsAbsent ? Tr("history.revisionDeleted") : row.IsPurged ? Tr("history.contentArchived") : Tr("history.reading"),
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                };
                var name = new TextBlock { Text = Badge(row) + row.Caption, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold };
                var note = new TextBlock
                {
                    Text = $"{(row.Time is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd", Catalog.FormatCulture) : "")}   {row.Description.Split('\n', 2)[0].Trim()}",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                note.Classes.Add("textMeta");
                Grid.SetRow(name, 1);
                Grid.SetRow(note, 2);
                var content = new Grid { RowDefinitions = new("*,Auto,Auto"), RowSpacing = 3,
                    Children = { image, state, name, note } };
                var tile = new ListBoxItem { Content = content, Tag = row };
                ToolTip.SetTip(tile, row.Label);
                Avalonia.Automation.AutomationProperties.SetName(tile, row.Label);
                tile.DoubleTapped += (_, e) =>
                {
                    if (current?.Version != row.Version) return;
                    e.Handled = true;
                    ShowLarge(row);
                };
                PictureTiles.Items.Add(tile);
                if (!row.IsAbsent && !row.IsPurged) pending.Add(FillTileAsync(row, image, state, token));
            }
            PictureTiles.SelectedItem = PictureTiles.Items.OfType<ListBoxItem>()
                .FirstOrDefault(t => (t.Tag as P4HistoryRevision)?.Version.Revision == focus) ?? PictureTiles.Items[0];
            P4ListMenu.FocusSelection(PictureTiles);
            await Task.WhenAll(pending);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                Status.Text = error.GetBaseException().Message;
                PageNumbers.Text = Tr("history.readFailed");
                NewerPage.IsEnabled = last < (int)Revisions.Maximum;
            }
        }
        finally { if (reading == request) reading = null; }
    }

    async Task FillTileAsync(P4HistoryRevision row, Image image, TextBlock state, CancellationToken token)
    {
        try
        {
            var bitmap = await ReadPictureAsync(row, 320, token);
            if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
            if (bitmap == null)
            {
                state.Text = Tr("history.noEmbeddedThumbnail");
                return;
            }
            image.Source = bitmap;
            state.IsVisible = false;
            if (current?.Version == row.Version && SheetMode.IsChecked == true) Fetch.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            state.Text = error is InvalidDataException && IsPackage ? Tr("history.enterToEnlarge") :
                IsPackage ? Tr("history.thumbnailFailed") : Tr("history.cannotPreviewRevision");
            ToolTip.SetTip(state, error.Message);
        }
    }

    // Keep the revision, never a tile or its bitmap. Pages release their images on navigation.
    P4HistoryRevision? pinnedPicture;

    sealed record PicturePair(P4AssetRevision Older, P4AssetRevision Newer)
    {
        public string Label => Tr("common.diffRange", Older.Revision, Newer.Revision);

        public static PicturePair? From(P4HistoryRevision? a, P4HistoryRevision? b)
        {
            if (a == null || b == null || a.Version.DepotPath != b.Version.DepotPath || a.Version == b.Version ||
                a.IsAbsent && b.IsAbsent || !P4ChangelistSource.CanDiffSubmitted(a) || !P4ChangelistSource.CanDiffSubmitted(b))
                return null;
            return a.Version.Revision < b.Version.Revision ? new(a.Version, b.Version) : new(b.Version, a.Version);
        }
    }

    PicturePair? SelectedPair() => SheetMode.IsChecked == true &&
        PictureTiles.SelectedItems is [ListBoxItem a, ListBoxItem b]
            ? PicturePair.From(a.Tag as P4HistoryRevision, b.Tag as P4HistoryRevision)
            : PicturePair.From(pinnedPicture, current);

    void UpdatePictureActions()
    {
        PinPicture.IsVisible = SheetMode.IsVisible && Revisions.Maximum > 1;
        PinPicture.IsEnabled = pinnedPicture != null ||
            current is { IsAbsent: false } && P4ChangelistSource.CanDiffSubmitted(current);
        PinPicture.Content = pinnedPicture != null ? Tr("history.unpinRevision", pinnedPicture.Version.Revision) :
            current != null ? Tr("history.pinRevision", current.Version.Revision) : Tr("history.pinOne");
        var pair = SelectedPair();
        ComparePictures.IsVisible = pair != null;
        ComparePictures.Content = pair?.Label;
        if (!SheetMode.IsVisible) return;
        if (pinnedPicture != null && current != null)
            Detail.Text = pair == null ? Tr("history.pinnedNeedOther", pinnedPicture.Version.Revision)
                : Tr("history.pinShortcutHint", pair.Label);
        else if (SheetMode.IsChecked == true)
            Detail.Text = Tr("history.pictureHelp");
        else
            Detail.Text = IsPackage ? Tr("history.packageThumbnailHelp")
                : Tr("history.readOnlyPreview");
    }

    void OnPinPicture(object? sender, RoutedEventArgs e)
    {
        if (!PinPicture.IsVisible || !PinPicture.IsEnabled) return;
        pinnedPicture = pinnedPicture == null ? current : null;
        UpdatePictureActions();
        if (SheetMode.IsChecked == true) P4ListMenu.FocusSelection(PictureTiles);
        else Revisions.Focus();
    }

    void CompareSelectedPictures()
    {
        if (SelectedPair() is { } pair) Close(new TimelineResult(pair.Older, CompareWith: pair.Newer));
    }

    void OnComparePictures(object? sender, RoutedEventArgs e) => CompareSelectedPictures();

    void OnPictureSelected(object? sender, SelectionChangedEventArgs e)
    {
        var selected = PictureTiles.SelectedItems;
        var multiple = selected?.Count > 1;
        SingleActions.IsVisible = SheetMode.IsEnabled = !multiple;
        if (multiple)
        {
            SelectVersion(null);
            var label = SelectedPair()?.Label;
            Caption.Text = label == null ? Tr("history.selectTwoRevisions") : Tr("history.ctrlDToDiff", label);
            return;
        }
        if (PictureTiles.SelectedItem is not ListBoxItem { Tag: P4HistoryRevision row, Content: Grid tile })
        {
            SelectVersion(null);
            return;
        }
        SelectVersion(row);
        Revisions.Value = row.Version.Revision;
        if (!IsPackage) Fetch.IsEnabled = tile.Children.OfType<Image>().Any(image => image.Source != null);
    }

    void BuildPictureMenu(P4ListMenu menu)
    {
        if (SelectedPair() is { } pair) menu.Add(pair.Label, CompareSelectedPictures, Key.D);
        if (PictureTiles.SelectedItem is not ListBoxItem { Tag: P4HistoryRevision row } ||
            current?.Version != row.Version) return;
        menu.Add(Tr("history.viewLargeRevision", row.Version.Revision), () => ShowLarge(row), Key.Enter, KeyModifiers.None,
            !row.IsAbsent && !row.IsPurged);
        if (InspectAsset.IsVisible)
            menu.Add(Tr("history.viewAssetProperties"), () => OnInspectAsset(null, new()), Key.Enter, KeyModifiers.Control, InspectAsset.IsEnabled);
        if (PinPicture.IsVisible)
            menu.Add((string)PinPicture.Content!, () => OnPinPicture(null, new()), Key.D, P4ListMenu.CtrlShift, PinPicture.IsEnabled);
        menu.Add(Tr("common.diffWithPrevious"), () => Close(new TimelineResult(row.Version, Start: HistoryStart.Previous)),
            pinnedPicture == null ? Key.D : Key.None, enabled: !row.IsPurged);
        menu.Add(Tr("common.diffWithLocal"), () => Close(new TimelineResult(row.Version, Start: HistoryStart.Local)),
            enabled: !row.IsPurged);
        menu.Add(Tr("history.locateInHistory"), () => OnLocate(null, new()));
        if (ViewCL.IsVisible) menu.Add(Tr("common.viewSubmittedChange", row.Change), () => OnChange(null, new()));
        if (CopyRevision.IsVisible)
            menu.Add(Tr("common.saveOutside", row.Version.Revision), () => OnSaveCopy(null, new()), Key.S, enabled: CopyRevision.IsEnabled);
        if (Fetch.IsVisible)
            menu.Add(Tr("common.getRevisionNumber", row.Version.Revision), () => OnFetch(null, new()),
                Key.G, KeyModifiers.Control | KeyModifiers.Alt, Fetch.IsEnabled);
        menu.Group();
        menu.Add(Tr("common.copyChangeNumber"), () => _ = P4ListMenu.CopyAsync(this, row.Change.ToString(),
            message => Detail.Text = message), Key.C);
        menu.Add(Tr("common.copyRevisionPath"), () => _ = P4ListMenu.CopyAsync(this, row.Version.Spec,
            message => Detail.Text = message), Key.C, P4ListMenu.CtrlShift);
    }

    void OnPage(object? sender, RoutedEventArgs e)
    {
        if (sender == OlderPage && nextOlder != null)
        {
            newerPages.Push(through);
            _ = ReadPageAsync(nextOlder.Value);
        }
        else if (sender == NewerPage && through < (int)Revisions.Maximum)
            _ = ReadPageAsync(newerPages.TryPop(out var page) ? page : Math.Min(through + PageSize, (int)Revisions.Maximum));
    }

    void OnPictureKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (PictureTiles.ItemCount == 0) return;
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
        {
            var index = PictureTiles.SelectedIndex;
            var next = e.Key switch
            {
                Key.Home => 0,
                Key.End => PictureTiles.ItemCount - 1,
                Key.Left => index - 1,
                Key.Right => index + 1,
                Key.Up => index - Columns,
                _ => index + Columns,
            };
            if (next >= 0 && next < PictureTiles.ItemCount)
            {
                PictureTiles.SelectedIndex = next;
                P4ListMenu.FocusSelection(PictureTiles);
            }
        }
        else if (e.Key == Key.Enter && current == null && ComparePictures.IsVisible) CompareSelectedPictures();
        else if (e.Key == Key.Enter && current != null) ShowLarge(current);
        else if (e.Key == Key.PageDown && OlderPage.IsEnabled) OnPage(OlderPage, e);
        else if (e.Key == Key.PageUp && NewerPage.IsEnabled) OnPage(NewerPage, e);
        else return;
        e.Handled = true;
    }

    void ShowLarge(P4HistoryRevision row)
    {
        Revisions.Value = row.Version.Revision;
        SheetMode.IsChecked = false;
        ChangeMode();
    }
}
