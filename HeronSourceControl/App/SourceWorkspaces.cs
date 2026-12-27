using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    readonly SemaphoreSlim launches = new(1);
    bool restoredSources;
    AssetWorkspace? perforce;
    WorkspaceTextComparison? p4Editor;
    readonly List<WorkspaceView> details = [];
    readonly Border tabStrip = new();
    readonly Button addSource = Tool(IconId.Plus, T("添加仓库或工作区", "Add repository or workspace"), () => { });
    bool InPerforce => main.Child is AssetWorkspace;
    bool InReview => main.Child == review;
    bool toolsVisible;

    static Border WorkspaceButton(string title, IconId icon, bool selected, string hint, Action select, Action? close = null)
    {
        var button = Flat("", select);
        var split = title.LastIndexOf(" · ", StringComparison.Ordinal);
        var name = Label(split > 0 ? title[..split] : title, selected ? Ink : Dim, 13, selected);
        if (icon == IconId.Shelve) name.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        name.MaxWidth = split > 0 ? 128 : 193;
        var face = Line(6, Icons.Create(icon, 15, selected ? Jade : Dim), name);
        if (split > 0)
        {
            var suffix = Label(title[(split + 1)..], selected ? Ink : Dim, 13);
            suffix.MaxWidth = 105;
            face.Children.Add(suffix);
        }
        button.Content = face;
        var row = Line(0, Tip(button, hint));
        if (close != null) row.Children.Add(Tool(IconId.Close, T("关闭标签", "Close tab"), close, 12));
        return new Border
        {
            Child = row, BorderThickness = new(0, 0, 0, 2), BorderBrush = selected ? Jade : Brushes.Transparent,
            Padding = new(2, 4, 2, 2), Background = selected ? Base : Brushes.Transparent
        };
    }

    public void RebuildHeader()
    {
        if (header.Child == null)
        {
            var menu = Tool(IconId.Menu, Tr("menu.file"), () => { }, 18);
            menu.Click += (_, _) => Popup(menu, MainMenu());
            // Keep the workspace picker anchored while Git status and P4 results arrive.
            header.Child = Columns("Auto,*,Auto", menu, tabStrip, addSource);
        }
        var home = T("我的变更", "My changes");
        var title = current != null ? $"{current.Target.Name} · {current.Target.Branch}" :
            InPerforce ? T("文件与变更列表", "Files and changelists") : ActiveReview?.Caption ?? home;
        Title = title + " — " + AppInfo.ProductName;
        var strip = Line(2, WorkspaceButton(home, IconId.Tree, InReview && activePin == null, home + "   Ctrl+1", ShowHome));
        void Tab(Border tab, bool selected)
        {
            strip.Children.Add(tab);
            if (selected) Dispatcher.UIThread.Post(() => tab.BringIntoView(), DispatcherPriority.Loaded);
        }
        foreach (var pin in pins)
        {
            var source = sources.GetValueOrDefault(pin.Source);
            var scope = source?.Scopes.FirstOrDefault(s => s.ID == pin);
            if (scope == null || source == null) continue;
            bool active = InReview && pin == activePin;
            Tab(WorkspaceButton(scope.TabTitle, source.Provider.Icon, active,
                source.Detail + "   " + scope.Title, () => ShowPin(pin), () => Unpin(pin)), active);
        }
        foreach (var page in details)
        {
            var selected = page == current;
            Tab(WorkspaceButton(page.Target.Name + " · Git", IconId.History, selected, page.Target.Folder,
                () => ShowProject(page), () => { details.Remove(page); if (selected) ShowHome(); else RebuildHeader(); }), selected);
        }
        if (toolsVisible) Tab(WorkspaceButton(T("文件与变更列表", "Files and changelists"), IconId.Diff, InPerforce,
            T("文件对比和 P4 操作", "Compare files and manage P4"), () => _ = Guard(() => ShowPerforce([]), this),
            () => { toolsVisible = false; if (InPerforce) ShowHome(); else RebuildHeader(); }), InPerforce);
        var scroll = Scroll(strip, true);
        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        scroll.PointerWheelChanged += (_, e) =>
        {
            if (scroll.Extent.Width <= scroll.Viewport.Width) return;
            scroll.Offset = scroll.Offset.WithX(scroll.Offset.X - (e.Delta.Y + e.Delta.X) * 90);
            e.Handled = true;
        };
        tabStrip.Child = scroll;
        if (activity.Parent is Border previous) previous.Child = null;
        var right = Line(3, Pad(activity, 5, 0));
        if (current != null) right.Children.Add(Tool(IconId.Search, T("搜索操作", "Actions") + "   Ctrl+Shift+A", FindAction));
        right.Children.Add(Tool(IconId.Diff, T("查看或对比文件", "View or compare files") + "   Ctrl+Shift+O", PickComparison));
        right.Children.Add(Tool(IconId.Gear, Tr("menu.app.settings") + "   Ctrl+Alt+S", Preferences, 17));
        Win32Properties.SetNonClientHitTestResult(right, Win32Properties.Win32HitTestValue.Client);
        TitleBarActions = right;
        projects.Child = current?.RepositoryBar();
    }

    internal void OpenP4Tools(P4WorkspaceRecord workspace) => _ = Guard(() => ShowPerforce([], workspace), this);

    internal async Task NavigateP4Async(P4WorkspaceRecord workspace, Key key, string? depot = null,
        HistoryStart start = HistoryStart.List)
    {
        await ShowPerforce([], workspace);
        if (InPerforce) perforce!.NavigateWorkspace(workspace, key, depot, start);
    }

    async Task ShowPerforce(string[] request, P4WorkspaceRecord? workspace = null)
    {
        HideDropdown();
        var first = perforce == null;
        perforce ??= new AssetWorkspace(AppInfo.P4SessionFile)
        {
            CreateTextEditor = () => p4Editor = new WorkspaceTextComparison(),
            DraftPaths = () => DirtyPaths,
            SaveSummaryEdit = DiffView.SaveSummaryEdit,
        };
        if (first) perforce.FilesChanged += ws =>
        {
            var client = clients.FirstOrDefault(c => c.ID == P4Changes.Key(ws));
            if (client != null) _ = client.Refresh();
        };
        if (!InPerforce)
        {
            current = null;
            toolsVisible = true;
            main.Child = perforce;
            RebuildHeader();
        }
        if (first) await perforce.StartAsync(request, workspace);
        else if (request.Length > 0) await perforce.OpenRequestAsync(request);
        else if (workspace != null) await perforce.ShowWorkspaceAsync(workspace);
    }

    async Task PickComparison()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("选择一个文件查看或两个文件对比", "Choose one file to inspect or two to compare"),
            AllowMultiple = true,
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 0) return;
        if (paths.Length > 2) throw new IOException(T("请只选择一个或两个文件。", "Choose one or two files."));
        if (App.TryPrepareLaunch(paths, out var request)) await DispatchLaunch(request);
    }

    // Serialize deliveries so an OS open request cannot be dropped during the first repository load.
    async Task DispatchLaunch(string[] request)
    {
        await launches.WaitAsync();
        try
        {
            if (closing) return;
            var first = main.Child == null;
            if (!restoredSources)
            {
                restoredSources = true;
                try
                {
                    restoring = true;
                    RestoreClients();
                    await Task.WhenAll(Settings.GetStringList("review.git").Where(Directory.Exists)
                        .Select(path => Guard(() => Open(path, activate: false), this)));
                    RestorePins();
                }
                finally { restoring = false; }
            }
            if (request.Length > 0 && request[0] != "--git")
            {
                await ShowPerforce(request is ["--p4"] ? [] : request);
                return;
            }
            var paths = request.Length == 0 ? [] : request[1..];
            restoring = first;
            if (first || paths.Length == 0) ShowHome();
            await Task.WhenAll(paths.Select((path, index) =>
                Guard(() => Open(path, activate: index == 0 && request.Length > 0), this)));
            restoring = false;
            if (first) RememberProjects();
            if (first && request.Length > 0 && paths.Length > 1)
            {
                foreach (var page in tabs) Pin(new(WorkspaceView.SourceID(page.Primary)), false);
            }
            RebuildHeader();
            if (first && request.Length == 0) _ = RestoreLastClient();
        }
        finally { restoring = false; launches.Release(); }
    }
}
