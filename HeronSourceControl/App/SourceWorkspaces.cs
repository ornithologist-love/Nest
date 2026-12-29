using HeronUAssetDiff;
using Heron.ClientControls.Tabs;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    readonly SemaphoreSlim launches = new(1);
    bool restoredSources;
    AssetWorkspace? perforce;
    WorkspaceTextComparison? p4Editor;
    readonly List<WorkspaceView> details = [];
    readonly Border tabStrip = new();
    readonly Button addSource = WorkspaceHeaderTab.Tool(Icons.Glyph(IconId.Plus), T("添加仓库或工作区", "Add repository or workspace"));
    bool InPerforce => main.Child is AssetWorkspace;
    bool InReview => main.Child == review;
    bool toolsVisible;

    static WorkspaceHeaderTab WorkspaceButton(string title, IconId icon, string hint, Action select, Action? close = null)
    {
        var tab = new WorkspaceHeaderTab(title, Icons.Glyph(icon), hint,
            close == null ? null : T("关闭标签", "Close tab"),
            icon == IconId.Shelve ? TextTrimming.PrefixCharacterEllipsis : null, fontResource: "DeckFont");
        tab.SelectButton.Click += async (_, _) => await Guard(() => { select(); return Task.CompletedTask; }, TopLevel.GetTopLevel(tab) as Window);
        if (tab.CloseButton is { } button && close != null)
            button.Click += async (_, _) => await Guard(() => { close(); return Task.CompletedTask; }, TopLevel.GetTopLevel(tab) as Window);
        return tab;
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
        var strip = new WorkspaceHeaderTabStrip { VerticalAlignment = V.Center };
        void Tab(WorkspaceHeaderTab tab, bool selected)
        {
            strip.Add(tab);
            if (!selected) return;
            strip.SelectedTab = tab;
            Dispatcher.UIThread.Post(() => tab.BringIntoView(), DispatcherPriority.Loaded);
        }
        Tab(WorkspaceButton(home, IconId.Tree, home + "   Ctrl+1", ShowHome), InReview && activePin == null);
        foreach (var pin in pins)
        {
            var source = sources.GetValueOrDefault(pin.Source);
            var scope = source?.Scopes.FirstOrDefault(s => s.ID == pin);
            if (scope == null || source == null) continue;
            bool active = InReview && pin == activePin;
            Tab(WorkspaceButton(scope.TabTitle, source.Provider.Icon,
                source.Detail + "   " + scope.Title, () => ShowPin(pin), () => Unpin(pin)), active);
        }
        foreach (var page in details)
        {
            var selected = page == current;
            Tab(WorkspaceButton(page.Target.Name + " · Git", IconId.History, page.Target.Folder,
                () => ShowProject(page), () => { details.Remove(page); if (selected) ShowHome(); else RebuildHeader(); }), selected);
        }
        if (toolsVisible) Tab(WorkspaceButton(T("文件与变更列表", "Files and changelists"), IconId.Diff,
            T("文件对比和 P4 操作", "Compare files and manage P4"), () => _ = Guard(() => ShowPerforce([]), this),
            () => { toolsVisible = false; if (InPerforce) ShowHome(); else RebuildHeader(); }), InPerforce);
        tabStrip.Child = strip;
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
