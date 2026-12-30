using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private readonly P4ChangelistSource peekSource = new();

    private CancellationTokenSource? shelfRead;
    private const int ReadingAllShelves = -1;
    private int shelfReadingNumber;
    private CancellationTokenSource? peekRead;
    private PendingFileItem? peekFile;
    private bool peekShelfLocal;
    private P4WorkspaceRecord? peekWorkspace;
    private P4StagedAssetPair? peekFiles;
    private DiffSessionView? peekView;
    private ComparisonLayout peekLayoutPreference;
    internal DiffSessionView? ActiveComparison => Peek.IsVisible ? peekView : null;

    private void LayoutFileSummary()
    {
        FollowDiff.IsVisible = !localMode && SelectedWorkspace != null;
        var preview = Peek.IsVisible;
        var show = !preview && FollowDiff.IsVisible && FollowDiff.IsChecked == true;
        SummaryDock.IsVisible = show;
        SummarySplitter.IsVisible = show || preview;
        SummaryAll.IsVisible = show && page == Page.Submitted;
        var columns = HomeContent.ColumnDefinitions;
        if (preview)
        {
            columns[0].MinWidth = 300;
            columns[0].Width = GridLength.Star;
            columns[1].Width = new(5);
            columns[2].MinWidth = 320;
            columns[2].Width = new GridLength(1.45, GridUnitType.Star);
            FollowSelection();
            return;
        }
        columns[0].MinWidth = show ? page == Page.Submitted ? 580 : 315 : 0;
        columns[0].Width = GridLength.Star;
        columns[1].Width = new(show ? 5 : 0);
        columns[2].MinWidth = show ? 266 : 0;
        columns[2].Width = show ? new GridLength(page == Page.Submitted ? 0.67 : 1.1, GridUnitType.Star) : new(0);
        FollowSelection();
    }

    private void OnDepotHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (disposed || SelectedWorkspace is not { } workspace) return;
        ShowFileHistory(workspace, null);
    }

    private void ConnectHistoryActions(DiffSessionView view, P4WorkspaceRecord ws)
    {
        view.GetRevision = version => LocalFiles.GetRevisionAsync(ws, version);
        view.GetLatest = version => LocalFiles.GetHistoryLatestAsync(ws, version);
        view.UndoRevision = (version, restore) => LocalFiles.UndoRevisionAsync(ws, version, restore);
        view.AddFileLocations = (menu, depot) => AddFileLocations(menu, depot, ws);
        var originalTitle = PeekTitle.Text;
        var originalDetail = PeekDetail.Text;
        var allowOpenFull = PeekOpenFull.IsVisible;
        view.HistoryPathChanged = path =>
        {
            if (disposed || !ReferenceEquals(view, peekView)) return;
            var original = path == null || path == peekFile?.DepotPath;
            PeekTitle.Text = original ? originalTitle : Path.GetFileName(P4ChangelistSource.DisplayPath(path!));
            PeekDetail.Text = original ? originalDetail : path;
            PeekOpenFull.IsVisible = original && allowOpenFull;
        };
        view.ViewSubmission = (change, depot) =>
        {
            if (ws == SelectedWorkspace) ShowSubmitted(ws.Root, change, depot: depot);
        };
    }

    internal void ShowFileHistory(P4WorkspaceRecord workspace, string? path, HistoryStart start = HistoryStart.List,
        P4AssetRevision? version = null)
    {
        OpenHistoryPanel(workspace, path, path == null ? null : view => view.LoadFileHistoryAsync(path, start, version));
    }

    private void OpenHistoryPanel(P4WorkspaceRecord workspace, string? path, Func<DiffSessionView, Task>? load)
    {
        if (disposed || workspace != SelectedWorkspace || LocalFiles.Busy || openingSubmit) return;
        ClearPeek();
        peekWorkspace = workspace;
        PeekTitle.Text = path == null ? "文件历史" : Path.GetFileName(path);
        PeekDetail.Text = path ?? $"工作区：{workspace.Name}";
        PeekOpenFull.IsVisible = false;
        ShowPeekStatus(null, loading: false);
        OpenPreview();

        peekView = new DiffSessionView();
        peekView.UseSidePeekLayout();
        peekView.LayoutPreference = peekLayoutPreference;
        peekView.LockRevisionInputs();
        ConnectHistoryActions(peekView, workspace);
        peekView.ConfigureHistory(peekSource, GetWorkDir(workspace), P4PendingService.ToConnection(workspace));
        // Start after attachment so the history request can track the originating keyboard focus.
        var panel = peekView;
        if (load != null) panel.Loaded += OnReady;
        PeekBody.Content = panel;
        void OnReady(object? sender, RoutedEventArgs e)
        {
            panel.Loaded -= OnReady;
            if (!disposed && ReferenceEquals(panel, peekView) && workspace == SelectedWorkspace)
                _ = load!(panel);
        }
    }


    private void CancelShelfRead()
    {
        var request = shelfRead;
        if (shelfReadingNumber == ReadingAllShelves) SearchShelvesButton.Content = "查搁置";
        shelfRead = null;
        shelfReadingNumber = 0;
        request?.Cancel();
    }

    private async void OnSearchShelves(object? sender, RoutedEventArgs e)
    {
        if (shelfReadingNumber == ReadingAllShelves)
        {
            CancelShelfRead();
            if (currentSnapshot != null) UpdatePendingSummary(currentSnapshot);
            return;
        }
        if (page != Page.Pending || GetEditWorkspaceForCreate() is not { } ws || onlySubmittedPaths != null ||
            currentSnapshot is not { } snapshot || string.IsNullOrWhiteSpace(FilterInput.Text)) return;
        var pending = snapshot.Changelists.Where(c => c.HasShelf && c.ShelfFiles == null).ToArray();
        if (pending.Length == 0) return;

        CancelShelfRead();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        shelfRead = request;
        shelfReadingNumber = ReadingAllShelves;
        var loaded = new Dictionary<int, PendingChangelistItem>();
        string? failure = null;
        try
        {
            // Read on request only. Never start one P4 command per keystroke.
            for (var i = 0; i < pending.Length; i++)
            {
                var cl = pending[i];
                SearchShelvesButton.Content = $"停止搜索 ({i + 1}/{pending.Length})";
                try
                {
                    var files = await peekSource.ReadShelfFilesAsync(cl.Number, GetWorkDir(ws),
                        P4PendingService.ToConnection(ws), request.Token);
                    loaded.Add(cl.Number, cl with { ShelfFiles = files });
                }
                catch (Exception error) when (!request.IsCancellationRequested)
                {
                    failure ??= $"CL {cl.Number} 读取失败，点「查搁置」重试。{error.GetBaseException().Message}";
                }
                if (request.IsCancellationRequested || !ReferenceEquals(currentSnapshot, snapshot) || page != Page.Pending || disposed) return;
            }
            currentSnapshot = snapshot with
            {
                Changelists = snapshot.Changelists.Select(c => loaded.GetValueOrDefault(c.Number, c)).ToArray(),
            };
            RebuildTree(retain: false);
            if (failure != null) SummaryText.Text = failure;
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(shelfRead, request))
            {
                shelfRead = null;
                shelfReadingNumber = 0;
                SearchShelvesButton.Content = "查搁置";
            }
        }
    }

    private async Task LoadShelfAsync(PendingTreeNode node)
    {
        if (disposed || loadCts != null || node.Kind != PendingNodeKind.Shelf ||
            currentSnapshot is not { } snapshot || !ReferenceEquals(snapshot.Workspace, SelectedWorkspace) ||
            node.Changelist is not { HasShelf: true, ShelfFiles: null } cl ||
            !snapshot.Changelists.Contains(cl))
            return;
        if (shelfRead != null && shelfReadingNumber == cl.Number) return;

        CancelShelfRead();
        using var request = new CancellationTokenSource();
        shelfRead = request;
        shelfReadingNumber = cl.Number;
        SummaryText.Text = $"正在读取 Shelf {cl.Number} 的文件…";
        try
        {
            var workspace = snapshot.Workspace;
            var files = await peekSource.ReadShelfFilesAsync(cl.Number, GetWorkDir(workspace),
                P4PendingService.ToConnection(workspace), request.Token);
            if (disposed || request.IsCancellationRequested || !ReferenceEquals(shelfRead, request) ||
                !ReferenceEquals(snapshot, currentSnapshot)) return;

            var updated = cl with { ShelfFiles = files };
            var liveRoot = roots.FirstOrDefault(root => root.ChangeNumber == cl.Number);
            var liveShelf = liveRoot?.GetVisibleChildren().SingleOrDefault(child => child.Kind == PendingNodeKind.Shelf);
            currentSnapshot = snapshot with
            {
                Changelists = snapshot.Changelists.Select(c => c.Number == cl.Number ? updated : c).ToArray(),
            };
            if (liveShelf != null)
            {
                liveShelf.Parent = liveRoot;
                PendingPathTreeBuilder.CompleteShelfLoad(liveShelf, updated, viewMode, FilterInput.Text);
                RefreshVisibleRows(keepViewport: true);
            }
            UpdatePendingSummary(currentSnapshot);
            if (page == Page.Pending && FollowDiff.IsChecked == true) FollowSelection();
            if (files.Count == 0) SummaryText.Text = $"Shelf {cl.Number} 没有搁置文件（可能只有 stream spec）。";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed && ReferenceEquals(shelfRead, request))
                SummaryText.Text = $"读取 Shelf {cl.Number} 失败：{error.GetBaseException().Message}。点击该 Shelf 重试。";
        }
        finally
        {
            if (ReferenceEquals(shelfRead, request))
            {
                shelfRead = null;
                shelfReadingNumber = 0;
            }
        }
    }

    private static string GetWorkDir(P4WorkspaceRecord workspace) =>
        Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();

    private async Task OpenPeekAsync(P4WorkspaceRecord workspace, PendingFileItem file, bool local = false,
        bool shelfLocal = false)
    {
        if (disposed || !ReferenceEquals(workspace, SelectedWorkspace)) return;
        if (ReferenceEquals(workspace, peekWorkspace) && peekFile == file && peekShelfLocal == shelfLocal &&
            (peekRead != null || peekView != null && Peek.IsVisible)) return;

        ClearPeek();
        using var request = new CancellationTokenSource();
        peekRead = request;
        peekWorkspace = workspace;
        peekFile = file;
        peekShelfLocal = shelfLocal;

        PeekTitle.Text = file.FileName;
        PeekDetail.Text = shelfLocal ? $"搁置 CL {file.ChangeNumber} → 本地 · {file.DepotPath}" : local ? $"{file.RevisionText} → 本地 · {file.DepotPath}" :
            $"{(file.IsShelved ? $"Shelf {file.ChangeNumber}" : file.ChangeNumber == 0 ? "default" : $"CL {file.ChangeNumber}")} · {file.Action} · {file.DepotPath}";
        PeekOpenFull.IsVisible = !local && !file.IsShelved && P4ChangelistSource.CanPreview(file);
        OpenPreview();
        ShowPeekStatus("正在加载文件对比…", loading: true);

        P4StagedAssetPair? files = null;
        DiffSessionView? view = null;
        try
        {
            // Let the pane and loading state paint before comparing a new file.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            request.Token.ThrowIfCancellationRequested();
            var asset = P4ChangelistSource.CreatePreviewAsset(file, GetWorkDir(workspace), P4PendingService.ToConnection(workspace));
            if (shelfLocal)
            {
                if (!file.IsShelved || file.IsRemoved || asset.Right == null)
                    throw new IOException("请选择有内容的搁置文件。");
                asset = asset with { Left = asset.Right, Right = null, UsesLocalRight = true };
            }
            files = await peekSource.StageAsync(asset, request.Token);
            request.Token.ThrowIfCancellationRequested();
            view = new DiffSessionView();
            view.UseSidePeekLayout();
            view.LayoutPreference = peekLayoutPreference;
            view.LockRevisionInputs();
            var rightLabel = asset.Right?.Spec ?? (asset.UsesLocalRight ? file.DepotPath + DiffInteraction.LocalSuffix : null);
            await view.OpenFilesAsync(files.LeftPath, files.RightPath, asset.Left?.Spec, rightLabel,
                title: file.FileName, compareMissingSide: true, isText: asset.IsText, cancellationToken: request.Token,
                workingRight: asset.UsesLocalRight && !shelfLocal, image: asset.IsImage);
            if (disposed || request.IsCancellationRequested || !ReferenceEquals(peekRead, request)) return;
            ConnectHistoryActions(view, workspace);
            view.ConfigureHistory(peekSource, asset.WorkspaceDirectory, asset.Connection, asset);
            peekFiles = files;
            peekView = view;
            files = null;
            view = null;
            PeekBody.Content = peekView;
            this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
            ShowPeekStatus(null, loading: false);

        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed && ReferenceEquals(peekRead, request))
                ShowPeekStatus(error.GetBaseException().Message, loading: false);
        }
        finally
        {
            view?.Dispose();
            files?.Dispose();
            if (ReferenceEquals(peekRead, request)) peekRead = null;
        }
    }

    private void ShowPeekStatus(string? message, bool loading)
    {
        PeekMessage.Text = message;
        PeekMessage.IsVisible = !string.IsNullOrWhiteSpace(message);
        PeekProgress.IsVisible = loading;
    }

    private void CancelPeekRead()
    {
        var request = peekRead;
        peekRead = null;
        request?.Cancel();
    }

    private void ClearPeek()
    {
        CancelPeekRead();

        PeekBody.Content = null;
        var previous = peekView;
        peekView = null;
        if (previous != null) peekLayoutPreference = previous.LayoutPreference;
        this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        if (peekFiles is { } files)
        {
            if (previous == null) files.Dispose();
            else previous.ReleaseFilesWhenIdle(files);
        }
        previous?.Dispose();
        peekFiles = null;
        peekFile = null;
        peekWorkspace = null;
    }

    private void OpenPreview()
    {
        if (Peek.IsVisible) return;
        Peek.IsVisible = true;
        LayoutFileSummary();
    }

    private void OnClosePreview(object? sender, RoutedEventArgs e) => ClosePreview();

    private void ClosePreview()
    {
        if (!Peek.IsVisible) return;
        // The pane's own close button and Esc leave focus inside a panel that is about to hide.
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual focused &&
            (ReferenceEquals(focused, Peek) || focused.GetVisualAncestors().Contains(Peek)))
            FocusCurrentList();
        Peek.IsVisible = false;
        ClearPeek();
        if (!disposed) LayoutFileSummary();
    }

    private void OnPeekOpenFullClick(object? sender, RoutedEventArgs e)
    {
        if (peekFile is not { IsShelved: false } file || peekWorkspace is not { } workspace ||
            !ReferenceEquals(workspace, SelectedWorkspace)) return;
        ClosePreview();
        OpenChangelistRequested?.Invoke(workspace, file.ChangeNumber, file.DepotPath);
    }
}
