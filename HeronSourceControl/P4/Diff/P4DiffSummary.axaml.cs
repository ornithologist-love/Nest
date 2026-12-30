using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HeronUAssetDiff.Core;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

internal sealed record P4SummaryEdit(P4WorkspaceRecord Workspace, PendingFileItem File, string Path, string Before,
    DiffSessionView.DecodedText After, TextDiffModel.AlignmentBlock Block, string Preview)
{
    public override string ToString() => File.FileName;
}

internal sealed record P4SummaryRow(string Label, string Text, bool Added = false, bool Removed = false, bool Folded = false,
    P4SummaryEdit? Edit = null, string? PropertyHint = null)
{
    public double LabelWidth => PropertyHint == null ? 50 : 132;
    public string Hint => PropertyHint ?? Text;
    public bool CanRestore => Edit != null;
}

// This pane never mounts the working editor. The selected file can change while
// a P4 print, a texture decode or an asset parse is still finishing.
public sealed partial class P4DiffSummary : UserControl
{
    CancellationTokenSource? current;
    internal event Action? OpenFull;
    Action<P4SummaryEdit>? restoreEdit;
    FileSystemWatcher? watcher;

    public P4DiffSummary()
    {
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => Reset();
    }

    void OnFull(object? sender, RoutedEventArgs e) => OpenFull?.Invoke();

    void OnRestore(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: P4SummaryRow { Edit: { } edit } } && edit.File.Action == "edit" &&
            Lines.Items.OfType<P4SummaryRow>().Any(row => ReferenceEquals(row.Edit, edit)))
            restoreEdit?.Invoke(edit);
    }

    // Only watch the exact local file of a rendered summary. Editors may replace
    // it by renaming a temporary file. Reset cancels the previous debounce/read.
    void Watch(string path, Action reload)
    {
        try
        {
            var active = watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            void Changed(object sender, FileSystemEventArgs e) => Dispatcher.UIThread.Post(() =>
            {
                if (watcher == active && IsEffectivelyVisible) reload();
            });
            active.Changed += Changed;
            active.Created += Changed;
            active.Deleted += Changed;
            active.Renamed += Changed;
            active.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            watcher = null;
        }
    }

    internal void Reset(string? message = null)
    {
        current?.Cancel();
        current = null;
        restoreEdit = null;
        watcher?.Dispose();
        watcher = null;
        Caption.Text = Tr("common.diffSummary");
        Detail.Text = message ?? Tr("diff.selectFileHint");
        FullDiff.IsEnabled = Working.IsVisible = Images.IsVisible = Lines.IsVisible = false;
        Lines.ItemsSource = null;
        var before = First.Source as Bitmap;
        var after = Second.Source as Bitmap;
        First.Source = Second.Source = null;
        before?.Dispose();
        after?.Dispose();
    }

    internal void ShowPending(P4ChangelistSource source, P4WorkspaceRecord ws, PendingFileItem file,
        Action<P4SummaryEdit>? restore = null, bool showPath = false)
    {
        var kind = file.IsShelved ? Tr("diff.shelvedCl", file.ChangeNumber) : Tr("common.local");
        var name = showPath ? DisplayPath(file.DepotPath) : file.FileName;
        _ = ShowAsync(source, $"{name}  ·  {kind}", _ =>
            Task.FromResult(CreatePreviewAsset(file, ws.Root, ws.ToConnection())), ws, file, restore, showPath);
    }

    internal void ShowVersions(P4ChangelistSource source, string root, P4WorkspaceConnection? connection,
        P4HistoryRevision latest, P4HistoryRevision? earlier = null, bool showPath = false)
    {
        var name = DisplayPath(showPath ? latest.Version.DepotPath : Path.GetFileName(latest.Version.DepotPath));
        _ = ShowAsync(source, $"{name}  ·  CL {latest.Change}", async token =>
        {
            if (latest.IsPurged || earlier?.IsPurged == true) throw new IOException(Tr("diff.contentGone"));
            var row = latest;
            if (earlier == null && row is { Action: "move/add", MovedFrom: null })
                row = await source.ReadHistoryRevisionAsync(root, connection, row.Version, token);
            var previous = earlier != null ? earlier.IsAbsent ? null : earlier.Version : row.MovedFrom ??
                (row.Version.Revision > 1 && row.Action is not ("add" or "branch" or "move/add")
                    ? row.Version with { Revision = row.Version.Revision - 1 } : null);
            var path = row.Version.DepotPath;
            return new(row.Change, path, row.Action, previous, row.IsAbsent ? null : row.Version, root)
            {
                Connection = connection,
                IsText = !IsImagePath(path) && HistoryIsText(row),
            };
        });
    }

    internal void ShowShelf(P4ChangelistSource source, P4WorkspaceRecord ws, PendingFileItem shelf,
        PendingFileItem? local = null, P4SharedShelf? shared = null)
    {
        var title = Tr("diff.pathShelved", DisplayPath(shelf.DepotPath), shelf.ChangeNumber);
        if (local != null) title += local.IsRemoved ? Tr("diff.toLocalDelete") : Tr("diff.toLocalCopy");
        _ = ShowAsync(source, title, async token =>
        {
            await source.VerifyShelfPreviewAsync(ws, shelf, shared, token);
            var stored = CreatePreviewAsset(shelf, ws.Root, ws.ToConnection());
            if (local == null) return stored;
            if (shelf.IsRemoved && local.IsRemoved)
                throw new IOException(Tr("diff.shelfAndLocalDeleted"));
            var update = CreatePreviewAsset(local, ws.Root, ws.ToConnection());
            return update with { Left = stored.Right };
        });
    }

    internal void ShowCorrection(P4ChangelistSource source, P4WorkspaceRecord ws, P4UndoPreview plan)
    {
        var path = plan.File.Depot;
        var scope = plan.Last == plan.File.Head ? Tr("diff.beforeAfterFix") : Tr("diff.undoDirectionOnly");
        _ = ShowAsync(source, $"{DisplayPath(path)}  ·  {scope}", async token =>
        {
            // Undo reverses the selected range. Its left side is the *end* of that range.
            var before = new P4AssetRevision(path, plan.Last);
            var after = plan.Action == "delete" || plan.First == 1 ? null : new P4AssetRevision(path, plan.First - 1);
            var row = await source.ReadHistoryRevisionAsync(ws.Root, ws.ToConnection(), before, token);
            if (row.IsAbsent || row.IsPurged) throw new IOException(Tr("diff.revisionNoPreview"));
            return new(row.Change, path, plan.Action, before, after, ws.Root)
            {
                Connection = ws.ToConnection(),
                IsText = !IsImagePath(path) && HistoryIsText(row),
            };
        });
    }

    internal void ShowSyncTarget(P4ChangelistSource source, P4WorkspaceRecord ws, P4SyncFile target)
    {
        var caption = DisplayPath(target.Depot) + (target.Action == "resolve"
            ? Tr("diff.haveVsTarget") : Tr("diff.beforeAfterSync"));
        _ = ShowAsync(source, caption, async token =>
        {
            var current = await ResolveHistoryFileAsync(ws, new(target.Depot, target.Revision), token);
            if (!LocalPaths.Equals(current.Path, target.Path) ||
                target.Have > 0 && current.Have != target.Have ||
                target.ExistedAtPreview is { } existed && existed != current.Exists ||
                target.Action is ("restore" or "added") && current.Exists ||
                target.Opened == null && current.Open)
                throw new IOException(Tr("diff.localChanged"));
            var before = target.Action is "added" or "restore" || current.Have <= 0 || !current.Exists
                ? null : new P4AssetRevision(target.Depot, current.Have);
            var after = target.Action == "deleted" ? null : new P4AssetRevision(target.Depot, target.Revision);
            if (before == null && after == null) throw new IOException(Tr("diff.localMissingAfterSync"));
            var row = await source.ReadHistoryRevisionAsync(ws.Root, ws.ToConnection(), (after ?? before)!, token);
            if (row.IsAbsent || row.IsPurged) throw new IOException(Tr("diff.noPreviewContent"));
            return new(row.Change, target.Depot, target.Action, before, after, ws.Root)
            {
                Connection = ws.ToConnection(),
                IsText = !IsImagePath(target.Depot) && HistoryIsText(row),
            };
        });
    }

    async Task ShowAsync(P4ChangelistSource source, string caption, Func<CancellationToken, Task<P4ChangelistAsset>> resolve,
        P4WorkspaceRecord? ws = null, PendingFileItem? file = null, Action<P4SummaryEdit>? restore = null, bool showPath = false)
    {
        Reset();
        FullDiff.IsVisible = OpenFull != null;
        restoreEdit = restore;
        using var request = current = new CancellationTokenSource();
        var token = request.Token;
        Caption.Text = caption;
        Detail.Text = Tr("diff.readingDiff");
        Working.IsVisible = true;
        Bitmap? before = null, after = null;
        try
        {
            // Scrolling through a CL should not download every file along the way.
            await Task.Delay(200, token);
            var asset = await resolve(token);
            token.ThrowIfCancellationRequested();
            string Label(P4AssetRevision? revision) => revision == null ? Tr("diff.noFile") :
                revision.ShelvedChange > 0 ? Tr("diff.shelvedCl", revision.ShelvedChange) :
                revision.DepotPath == asset.DepotPath ? $"#{revision.Revision}" : DisplayPath(Path.GetFileName(revision.Spec));
            var pair = $"{Label(asset.Left)} → {(asset.UsesLocalRight ? Tr("common.local") : Label(asset.Right))}";
            Detail.Text = pair;
            FullDiff.IsEnabled = true;
            using var files = await source.StageAsync(asset, token);
            token.ThrowIfCancellationRequested();
            if (ws != null && file != null && asset.UsesLocalRight && files.RightPath != null)
                Watch(files.RightPath, () => ShowPending(source, ws, file, restore, showPath));
            if (asset.IsImage)
            {
                before = await Task.Run(() => Decode(files.LeftPath), token);
                after = await Task.Run(() => Decode(files.RightPath), token);
            }
            else
            {
                var summary = asset.IsText
                    ? await Task.Run(() => TextSummaryAsync(files, ws, restore == null ? null : file, token), token)
                    : await Task.Run(() => AssetSummary(files, token), token);
                token.ThrowIfCancellationRequested();
                Detail.Text = $"{pair}  ·  {summary.Message}";
                Lines.ItemsSource = summary.Rows;
                Lines.IsVisible = summary.Rows.Length > 0;
                if (Lines.IsVisible) Lines.ScrollIntoView(0);
                before = AssetVisualSummary.DecodeThumbnail(summary.Left);
                after = AssetVisualSummary.DecodeThumbnail(summary.Right);
            }
            token.ThrowIfCancellationRequested();
            var pictures = before != null || after != null;
            var split = pictures && Lines.IsVisible;
            Grid.SetRow(Lines, split ? 3 : 2);
            Grid.SetRowSpan(Lines, split ? 1 : 2);
            Grid.SetRowSpan(Images, split ? 1 : 2);
            if (pictures)
            {
                First.Source = before;
                Second.Source = after;
                FirstLabel.Text = Label(asset.Left) + (asset.IsImage || before == null ? "" : Tr("diff.embeddedThumb"));
                SecondLabel.Text = (asset.UsesLocalRight ? Tr("common.myLocalCopy") : Label(asset.Right)) +
                    (asset.IsImage || after == null ? "" : Tr("diff.embeddedThumb"));
                // Keep both revisions on their own side even if just one has a UE thumbnail.
                // Added and deleted files legitimately have only one side.
                NoThumbnail.IsVisible = !asset.IsImage && files.LeftPath != null && files.RightPath != null &&
                    (before == null || after == null);
                Grid.SetColumn(NoThumbnail, before == null ? 0 : 1);
                Images.ColumnDefinitions[0].Width = before != null || NoThumbnail.IsVisible ? GridLength.Star : new(0);
                Images.ColumnDefinitions[1].Width = after != null || NoThumbnail.IsVisible ? GridLength.Star : new(0);
                Images.IsVisible = true;
                before = after = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (current == request) Detail.Text = error.GetBaseException().Message;
        }
        finally
        {
            before?.Dispose();
            after?.Dispose();
            if (current == request)
            {
                current = null;
                Working.IsVisible = false;
            }
        }
    }

    static Bitmap? Decode(string? path)
    {
        if (path == null) return null;
        using var stream = File.OpenRead(path);
        return Bitmap.DecodeToWidth(stream, 768);
    }

    sealed record Summary(string Message, P4SummaryRow[] Rows, AssetThumbnail? Left = null, AssetThumbnail? Right = null);

    static async Task<Summary> TextSummaryAsync(P4StagedAssetPair files, P4WorkspaceRecord? workspace,
        PendingFileItem? file, CancellationToken token)
    {
        var left = await DiffSessionView.ReadTextFileAsync(files.LeftPath, true, token);
        var right = await DiffSessionView.ReadTextFileAsync(files.RightPath, true, token);
        var model = TextDiffModel.Build(new("", left?.Content, right?.Content, null, null, left?.HasBom, right?.HasBom), token);
        var stats = model.Statistics;
        if (stats.Changes == 0) return new(model.FormatDifference ?? (left == null ? Tr("diff.addedEmptyFile") :
            right == null ? Tr("diff.deletedEmptyFile") : Tr("diff.textUnchanged")), []);
        var projection = model.Project(unified: true, hideUnchanged: true, token);
        var count = Math.Min(projection.RowCount, 500);
        var rows = new P4SummaryRow[count];
        for (int i = 0; i < count; i++)
        {
            var row = projection.GetRow(i);
            var line = row.Unified;
            if (line == null) rows[i] = new("…", Tr("diff.omittedLines", row.HiddenLines), Folded: true);
            else
            {
                var prefix = line.Kind switch { TextDiffLineKind.Added => "+", TextDiffLineKind.Removed => "−", _ => "" };
                rows[i] = new($"{prefix}{line.SourceLine}", line.Text, line.Kind == TextDiffLineKind.Added, line.Kind == TextDiffLineKind.Removed);
            }
        }
        if (file is { IsShelved: false, Action: "edit", Unresolved: false, HaveRevision: > 0 } && workspace != null &&
            files.RightPath != null && left != null && right != null && model.CoverageNote == null &&
            !HasBareCR(left.Content) && !HasBareCR(right.Content))
        {
            var index = 0;
            foreach (var block in model.ChangeBlocks())
            {
                var start = projection.ChangeRows[index++];
                var length = block.OldCount + block.NewCount;
                if (start + length > count) break; // Never offer to roll back a partially displayed block.
                var preview = string.Join("\n", rows.Skip(start).Take(length).Select(r => r.Label + "   " + r.Text));
                rows[start] = rows[start] with
                {
                    Edit = new(workspace, file, files.RightPath, left.Content, right, block, preview),
                };
            }
        }
        var detail = Tr("diff.summaryDiffStats", stats.Changes, stats.AddedLines, stats.RemovedLines);
        if (model.FormatDifference != null) detail += " · " + model.FormatDifference;
        if (model.CoverageNote != null) detail += " · " + model.CoverageNote;
        if (projection.RowCount > count) detail += Tr("diff.showingFirstLines", count);
        return new(detail, rows);
    }

    // The desktop editor indexes line ranges by LF, including CRLF.
    static bool HasBareCR(string text)
    {
        for (var i = text.IndexOf('\r'); i >= 0; i = text.IndexOf('\r', i + 2))
            if (i + 1 == text.Length || text[i + 1] != '\n') return true;
        return false;
    }

    static Summary AssetSummary(P4StagedAssetPair files, CancellationToken token)
    {
        var left = files.LeftPath == null ? null : AssetSnapshotReader.Read(files.LeftPath, token);
        token.ThrowIfCancellationRequested();
        var right = files.RightPath == null ? null : AssetSnapshotReader.Read(files.RightPath, token);
        token.ThrowIfCancellationRequested();
        if (left is { IsReadable: false } || right is { IsReadable: false }) return new(Tr("diff.cannotReadAsset"), []);
        if (left == null || right == null)
            return new(left == null ? Tr("diff.addedUeAsset") : Tr("diff.removedUeAsset"), [], left?.Thumbnail, right?.Thumbnail);
        var compared = AssetSnapshotComparer.Analyze(left, right, false, token);
        var overview = OverviewReport.Build(left, right, compared);
        return new(overview.Headline, overview.Rows.Select(r =>
            new P4SummaryRow(r.Label, r.Text, PropertyHint: r.Tooltip ?? $"{r.Label}\n{r.Text}")).ToArray(),
            left.Thumbnail, right.Thumbnail);
    }
}
