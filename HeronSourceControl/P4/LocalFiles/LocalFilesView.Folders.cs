using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

internal sealed record WorkspaceFolderRow(string Folder, string Name, int Depth, string Arrow)
{
    public Thickness Indent => new(Math.Min(Depth * 14, 112), 0, 0, 0);
    public bool CanExpand => Arrow.Length != 0;
    public Bitmap Icon => P4VIcons.DepotFolderIcon;
}

public sealed partial class LocalFilesView
{
    sealed record Visit(string Folder, string Query, string? Focus, int Filter);
    readonly List<Visit> backwards = [], forwards = [];
    readonly Dictionary<string, string[]> children = new(LocalPaths);
    readonly HashSet<string> expanded = new(LocalPaths);
    readonly Dictionary<string, CancellationTokenSource> expanding = new(LocalPaths);
    private ListBox Folders = null!;
    private Action openFiles = null!;

    Visit CurrentVisit() => new(folder, query, (CurrentList.SelectedItem as LocalFileRow)?.File.Path, Filter.SelectedIndex);

    void RememberLocation()
    {
        if (backwards.Count == 64) backwards.RemoveAt(0);
        backwards.Add(CurrentVisit());
        forwards.Clear();
    }

    void OnTravel(object? sender, RoutedEventArgs e)
    {
        var back = sender == BackButton;
        var source = back ? backwards : forwards;
        if (Busy || source.Count == 0) return;
        var next = source[^1];
        source.RemoveAt(source.Count - 1);
        (back ? forwards : backwards).Add(CurrentVisit());
        _ = NavigateAsync(next.Folder, next.Query, next.Focus, next.Filter);
    }

    internal void AttachTree(ListBox folders, Action showFiles)
    {
        Folders = folders;
        openFiles = showFiles;
        Folders.Tapped += OnFolderTapped;
        P4ListMenu.Attach(Folders, BuildFolderMenu);
    }

    void EnterFolder(string path)
    {
        if (Busy || disposed) return;
        openFiles();
        _ = NavigateAsync(path);
    }

    void ResetTree()
    {
        backwards.Clear();
        forwards.Clear();
        children.Clear();
        expanded.Clear();
        foreach (var watch in expanding.Values.ToArray()) watch.Cancel();
        expanding.Clear();
        Folders.ItemsSource = null;
    }

    // Only visible rows are materialized. Navigation reuses the directory
    // listing; only expanding a separate branch needs a folders-only query.
    void DisplayDirectory(P4WorkspaceRecord ws, P4LocalListing result, bool refresh)
    {
        if (query.Length == 0)
        {
            if (expanding.Remove(folder, out var loading)) loading.Cancel();
            children[folder] = result.Rows.Where(f => f.IsFolder).Select(f => f.Path).ToArray();
            if (!refresh || Folders.ItemCount == 0) expanded.Add(folder);
        }
        var current = folder;
        while (!LocalPaths.Equals(current, Path.TrimEndingDirectorySeparator(ws.Root)) &&
               Path.GetDirectoryName(current) is { } parent)
        {
            expanded.Add(parent);
            current = parent;
        }
        RenderTree(folder);
    }

    void RenderTree(string? select = null)
    {
        if (disposed || workspace == null) return;
        var root = Path.TrimEndingDirectorySeparator(workspace.Root);
        var trail = new Dictionary<string, string>(LocalPaths);
        var path = folder;
        while (!LocalPaths.Equals(path, root) && Path.GetDirectoryName(path) is { } parent)
        {
            trail[parent] = path;
            path = parent;
        }
        var rows = new List<WorkspaceFolderRow>();
        void Add(string dir, int depth)
        {
            var open = expanded.Contains(dir);
            children.TryGetValue(dir, out var dirs);
            trail.TryGetValue(dir, out var next);
            var arrow = expanding.ContainsKey(dir) ? "…" : dirs is { Length: 0 } && next == null ? "" : open ? "▾" : "▸";
            rows.Add(new(dir, depth == 0 ? workspace.Name : Path.GetFileName(dir), depth, arrow));
            if (!open) return;
            if (dirs != null) foreach (var child in dirs) Add(child, depth + 1);
            // A direct path/pending-file jump can skip intermediate levels.
            // Keep the trail visible without fetching every ancestor.
            if (next != null && (dirs == null || !dirs.Contains(next, LocalPaths))) Add(next, depth + 1);
        }
        Add(root, 0);
        var focused = Folders.IsKeyboardFocusWithin;
        select ??= (Folders.SelectedItem as WorkspaceFolderRow)?.Folder ?? folder;
        var index = rows.FindIndex(item => LocalPaths.Equals(item.Folder, select));
        Folders.ItemsSource = rows;
        Folders.SelectedIndex = index;
        if (index >= 0) Folders.ScrollIntoView(index);
        if (focused) P4ListMenu.FocusSelection(Folders);
    }

    async Task ToggleBranchAsync(WorkspaceFolderRow row)
    {
        if (Busy || !row.CanExpand || workspace is not { } ws) return;
        var path = row.Folder;
        if (expanded.Remove(path))
        {
            if (expanding.Remove(path, out var old)) old.Cancel();
            RenderTree(path);
            return;
        }
        expanded.Add(path);
        if (children.ContainsKey(path)) { RenderTree(path); return; }
        using var request = new CancellationTokenSource();
        expanding[path] = request;
        RenderTree(path);
        try
        {
            var result = await ReadChildFoldersAsync(ws, path, request.Token);
            if (!request.IsCancellationRequested) children[path] = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request.IsCancellationRequested) return;
            expanded.Remove(path);
            SetMessage(error.GetBaseException().Message, true);
        }
        finally
        {
            if (expanding.TryGetValue(path, out var pending) && pending == request)
            {
                expanding.Remove(path);
                RenderTree();
            }
        }
    }

    internal void OnExpandFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WorkspaceFolderRow row }) _ = ToggleBranchAsync(row);
    }

    void OnFolderTapped(object? sender, TappedEventArgs e)
    {
        if (Busy || e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is WorkspaceFolderRow row)
            EnterFolder(row.Folder);
    }

    internal bool FolderKey(Key key)
    {
        if (Folders.SelectedItem is not WorkspaceFolderRow row || key is not (Key.Left or Key.Right or Key.Enter)) return false;
        if (key == Key.Enter) EnterFolder(row.Folder);
        else if (expanded.Contains(row.Folder) == (key == Key.Left) && row.CanExpand) _ = ToggleBranchAsync(row);
        else
        {
            var target = key == Key.Left ? Path.GetDirectoryName(row.Folder) : children.GetValueOrDefault(row.Folder)?.FirstOrDefault();
            if (target != null && Folders.Items.OfType<WorkspaceFolderRow>().FirstOrDefault(r => LocalPaths.Equals(r.Folder, target)) is { } next)
            {
                Folders.SelectedItem = next;
                P4ListMenu.FocusSelection(Folders);
            }
        }
        return true;
    }

    void BuildFolderMenu(P4ListMenu menu)
    {
        if (Busy || Folders.SelectedItem is not WorkspaceFolderRow row) return;
        var dir = new P4LocalFile(row.Folder, true, Directory.Exists(row.Folder));
        var ready = reading == null && listing is { Warning: null };
        menu.Add(Tr("files.folder.enter"), () => EnterFolder(dir.Path), Key.Enter, KeyModifiers.None);
        menu.Add(Tr("common.folderHistory"), () => SubmittedRequested?.Invoke(dir.Path, null), Key.T);
        menu.Group();
        menu.Add(Tr("files.folder.sync"), () => RequestSync([dir]), Key.G, P4ListMenu.CtrlShift, ready);
        menu.Add(Tr("files.folder.getRevision"), () => _ = ChooseRevisionAsync(dir), enabled: ready);
        menu.Add(Tr("files.folder.checkout"), () => OpenFiles(false, [dir]), Key.E, enabled: ready);
        menu.Add(Tr("files.reconcile.menu"), () => Reconcile([dir]), enabled: ready);
        menu.Add(Tr("files.repair.menu"), () => RepairMissing([dir]), enabled: ready);
        menu.Add(Tr("files.resolve.folder"), () => ResolveFolder(dir), enabled: ready);
        menu.Add(Tr("files.folder.revert"), () => _ = RevertAsync(false, scope: [dir]), Key.R, enabled: ready);
        menu.Add(Tr("files.folder.submit"), () => SubmitLocal([dir]), Key.S, enabled: ready);
        menu.Add(Tr("files.submit.checkMissed"), () => SubmitLocal([dir], checkOffline: true), enabled: ready);
        menu.Group();
        AddBookmarkItem(menu, dir.Path);
        if (dir.Exists) menu.Add(Tr("common.showInExplorer"), () => _ = RevealAsync(dir.Path), Key.S, P4ListMenu.CtrlShift);
        menu.Add(Tr("common.copyLocalPath"), () => _ = CopyAsync(dir.Path), Key.C);
    }
}
