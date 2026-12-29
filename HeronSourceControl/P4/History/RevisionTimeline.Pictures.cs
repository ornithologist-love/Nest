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
                        throw new InvalidDataException("无法从包头读取缩略图。可读取完整包看图，或按 Ctrl+Enter 查看属性。", e);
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
        SheetMode.Content = sheet ? "查看大图" : "按图找版本";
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
        PageNumbers.Text = $"正在读取 #{last} 及之前的版本…";
        Status.Text = "正在读取图片历史…";
        try
        {
            var page = await source.ReadHistoryAsync(root, connection, depot, last, token, PageSize);
            token.ThrowIfCancellationRequested();
            if (page.Revisions.Count == 0) throw new IOException("未找到这一页的文件版本。");
            nextOlder = page.NextRevision;
            NewerPage.IsEnabled = last < (int)Revisions.Maximum;
            OlderPage.IsEnabled = nextOlder != null;
            Status.Text = "";
            PageNumbers.Text = $"#{page.Revisions[0].Version.Revision} – #{page.Revisions[^1].Version.Revision}   /   共 {(int)Revisions.Maximum} 版";
            var pending = new List<Task>();
            foreach (var row in page.Revisions)
            {
                var image = new Image { Stretch = Stretch.Uniform };
                var state = new TextBlock
                {
                    Text = row.IsAbsent ? "此版已删除" : row.IsPurged ? "内容已归档" : "正在读取…",
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                };
                var name = new TextBlock { Text = Badge(row) + row.Caption, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold };
                var note = new TextBlock
                {
                    Text = $"{row.Time?.ToLocalTime():yyyy-MM-dd}   {row.Description.Split('\n', 2)[0].Trim()}",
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
                PageNumbers.Text = "读取失败";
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
                state.Text = "无内嵌缩略图";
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
            state.Text = error is InvalidDataException && IsPackage ? "回车放大，可读取完整包" :
                IsPackage ? "未能读取缩略图" : "无法预览此版";
            ToolTip.SetTip(state, error.Message);
        }
    }

    // Keep the revision, never a tile or its bitmap. Pages release their images on navigation.
    P4HistoryRevision? pinnedPicture;

    sealed record PicturePair(P4AssetRevision Older, P4AssetRevision Newer)
    {
        public string Label => $"对比 #{Older.Revision} → #{Newer.Revision}";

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
        PinPicture.Content = pinnedPicture != null ? $"取消固定 #{pinnedPicture.Version.Revision}" :
            current != null ? $"固定 #{current.Version.Revision} 做对比" : "固定一版做对比";
        var pair = SelectedPair();
        ComparePictures.IsVisible = pair != null;
        ComparePictures.Content = pair?.Label;
        if (!SheetMode.IsVisible) return;
        if (pinnedPicture != null && current != null)
            Detail.Text = pair == null ? $"已固定 #{pinnedPicture.Version.Revision}，请再选一个不同的可对比版本。"
                : $"Ctrl+D {pair.Label} · Ctrl+Shift+D 取消固定";
        else if (SheetMode.IsChecked == true)
            Detail.Text = "双击放大。拖到另一版或按住 Ctrl 选两版后按 Ctrl+D 对比。跨页可先固定一版。";
        else
            Detail.Text = IsPackage ? "包内缩略图 · Ctrl+Enter 查看属性 · Ctrl+D 与前一版对比"
                : "只读预览 · 本地文件保持不变";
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
            Caption.Text = label == null ? "请选择两个可对比的版本。" : $"{label} · 按 Ctrl+D 查看差异";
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
        menu.Add($"查看大图 #{row.Version.Revision}", () => ShowLarge(row), Key.Enter, KeyModifiers.None,
            !row.IsAbsent && !row.IsPurged);
        if (InspectAsset.IsVisible)
            menu.Add("查看资产属性", () => OnInspectAsset(null, new()), Key.Enter, KeyModifiers.Control, InspectAsset.IsEnabled);
        if (PinPicture.IsVisible)
            menu.Add((string)PinPicture.Content!, () => OnPinPicture(null, new()), Key.D, P4ListMenu.CtrlShift, PinPicture.IsEnabled);
        menu.Add("与前一版对比", () => Close(new TimelineResult(row.Version, Start: HistoryStart.Previous)),
            pinnedPicture == null ? Key.D : Key.None, enabled: !row.IsPurged);
        menu.Add("与本地文件对比", () => Close(new TimelineResult(row.Version, Start: HistoryStart.Local)),
            enabled: !row.IsPurged);
        menu.Add("定位到历史", () => OnLocate(null, new()));
        if (ViewCL.IsVisible) menu.Add($"查看提交 CL {row.Change}", () => OnChange(null, new()));
        if (CopyRevision.IsVisible)
            menu.Add($"另存 #{row.Version.Revision} 到工作区外…", () => OnSaveCopy(null, new()), Key.S, enabled: CopyRevision.IsEnabled);
        if (Fetch.IsVisible)
            menu.Add($"获取 #{row.Version.Revision} 到本地…", () => OnFetch(null, new()),
                Key.G, KeyModifiers.Control | KeyModifiers.Alt, Fetch.IsEnabled);
        menu.Group();
        menu.Add("复制 CL 编号", () => _ = P4ListMenu.CopyAsync(this, row.Change.ToString(),
            message => Detail.Text = message), Key.C);
        menu.Add("复制带版本的路径", () => _ = P4ListMenu.CopyAsync(this, row.Version.Spec,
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
