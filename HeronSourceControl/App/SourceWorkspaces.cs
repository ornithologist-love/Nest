using HeronUAssetDiff;
using Heron.ClientControls.Tabs;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    readonly SemaphoreSlim launches = new(1);
    bool restoredSources;
    readonly Dictionary<string, AssetWorkspace> p4Pages = new();
    readonly Dictionary<string, WorkspaceTextComparison> p4Editors = new();
    AssetWorkspace? perforce => main.Child as AssetWorkspace;
    const string Comparison = "comparison";
    string? ActiveWorkspace => InPerforce ? p4Pages.FirstOrDefault(pair => pair.Value == perforce).Key : null;
    readonly Border tabStrip = new();
    readonly Button addSource = WorkspaceHeaderTab.Tool(Icons.Glyph(IconId.Plus), T("添加仓库或工作区", "Add repository or workspace"));
    bool InPerforce => main.Child is AssetWorkspace;
    bool InReview => main.Child == review;

    static WorkspaceHeaderTab WorkspaceButton(string title, IconId icon, string hint, Action select, Action? close = null)
    {
        var tab = new WorkspaceHeaderTab(title, Icons.Glyph(icon), hint,
            close == null ? null : T("关闭标签", "Close tab"),
            TextTrimming.None, fontResource: "DeckFont", maxTitleWidth: double.PositiveInfinity);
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
        var active = ActiveWorkspace;
        var title = current != null ? $"{current.Target.Name} · {current.Target.Branch}" :
            InPerforce ? clients.FirstOrDefault(c => c.ID == active)?.Workspace.Name ?? T("文件对比", "File comparison") :
            ActiveReview?.Caption ?? home;
        Title = title + " — " + AppInfo.ProductName;
        var strip = new WorkspaceHeaderTabStrip { VerticalAlignment = V.Center };
        void Tab(WorkspaceHeaderTab tab, bool selected)
        {
            strip.Add(tab);
            if (!selected) return;
            strip.SelectedTab = tab;
            Dispatcher.UIThread.Post(() => tab.BringIntoView(), DispatcherPriority.Loaded);
        }
        foreach (var page in tabs)
        {
            var root = page.Primary;
            var selected = current == page || InReview && page.Roots.Any(r => WorkspaceView.SourceID(r) == ActiveID?.Source);
            Tab(WorkspaceButton(root.Name + " · Git", IconId.History, root.Folder,
                () => ShowProject(page), () => _ = Guard(() => CloseProject(page), this)), selected);
        }
        foreach (var client in clients)
        {
            var ws = client.Workspace;
            Tab(WorkspaceButton(ws.Name, IconId.Module, ws.Name + "\n" + ws.Root + "\n" + ws.P4Port,
                () => OpenP4Tools(ws), () => _ = Guard(() => RemoveClient(client), this)),
                active == client.ID || InReview && ActiveID?.Source == client.ID);
        }
        if (p4Pages.ContainsKey(Comparison))
            Tab(WorkspaceButton(T("文件对比", "File comparison"), IconId.Diff, T("文件对比", "File comparison"),
                () => ActivatePage(Comparison), () => _ = Guard(async () =>
                {
                    if (await CloseP4Page(Comparison)) RebuildHeader();
                }, this)), active == Comparison);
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
        if (ActiveWorkspace == P4Changes.Key(workspace)) perforce!.NavigateWorkspace(workspace, key, depot, start);
    }

    void ActivatePage(string key)
    {
        HideDropdown();
        current = null;
        main.Child = p4Pages[key];
        RebuildHeader();
    }

    async Task<bool> CanCloseP4Editors()
    {
        foreach (var page in p4Pages.Values.ToArray())
            if (!await page.CanCloseTextAsync(this)) return false;
        return true;
    }

    async Task<bool> CloseP4Page(string key)
    {
        if (!p4Pages.TryGetValue(key, out var page)) return true;
        if (!await page.CanCloseTextAsync(this)) return false;
        var selected = perforce == page;
        p4Pages.Remove(key);
        p4Editors.Remove(key);
        page.Dispose();
        if (selected) ShowNextWorkspace();
        return true;
    }

    void ShowNextWorkspace()
    {
        if (clients.FirstOrDefault(c => p4Pages.ContainsKey(c.ID)) is { } open) ActivatePage(open.ID);
        else if (tabs.FirstOrDefault() is { } git) ShowProject(git);
        else if (clients.FirstOrDefault() is { } client) OpenP4Tools(client.Workspace);
        else if (p4Pages.ContainsKey(Comparison)) ActivatePage(Comparison);
        else ShowHome();
    }

    async Task ShowPerforce(string[] request, P4WorkspaceRecord? workspace = null)
    {
        HideDropdown();
        if (workspace == null && request.Length == 0)
        {
            workspace = clients.FirstOrDefault(c => c.ID == ActiveWorkspace)?.Workspace ?? clients.FirstOrDefault()?.Workspace;
            if (workspace == null)
            {
                var found = await new P4PendingService().DiscoverWorkspacesAsync(reviewLifetime.Token);
                var preferred = new SessionMemory(AppInfo.P4SessionFile).Load()?.PendingWorkspace;
                workspace = found.FirstOrDefault(w => w.Name == preferred) ?? found.FirstOrDefault(w => w.IsDefault) ?? found.FirstOrDefault();
                if (closing) return;
                if (workspace == null) { ShowHome(); PickClient(addSource); return; }
            }
        }
        if (request is ["--p4v-cl" or "--p4v-files", _, var port, var user, var name, ..])
            workspace = clients.FirstOrDefault(c => c.Workspace.Name == name && c.Workspace.P4Port == port &&
                (Empty(c.Workspace.P4User) ?? c.Workspace.Owner) == user)?.Workspace;
        else if (request is ["--cl", ..])
            workspace = clients.FirstOrDefault(c => c.ID == ActiveWorkspace)?.Workspace ?? clients.FirstOrDefault()?.Workspace;

        var key = workspace == null ? Comparison : P4Changes.Key(workspace);
        if (workspace != null && clients.All(c => c.ID != key))
        {
            clients.Add(new P4Changes(this, workspace));
            RememberClients();
        }
        if (p4Pages.TryGetValue(key, out var existing))
        {
            ActivatePage(key);
            if (request.Length > 0) await existing.OpenRequestAsync(request);
            else existing.OnActivated();
            return;
        }
        var session = key == Comparison ? AppInfo.P4SessionFile : Path.Combine(AppInfo.DataDirectory,
            "p4-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))) + ".json");
        var page = new AssetWorkspace(session)
        {
            CreateTextEditor = () => p4Editors[key] = new WorkspaceTextComparison(),
            DraftPaths = () => DirtyPaths,
            SaveSummaryEdit = DiffView.SaveSummaryEdit,
        };
        var tools = new FileTreeTools(page.Pending.ToggleFileLayout, page.Pending.SetAllExpanded);
        page.Pending.AttachTreeTools(tools.Panel, tools.Update);
        page.FilesChanged += ws =>
        {
            var client = clients.FirstOrDefault(c => c.ID == P4Changes.Key(ws));
            if (client != null && InReview) _ = client.Refresh();
        };
        p4Pages.Add(key, page);
        ActivatePage(key);
        await page.StartAsync(request, workspace);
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
            await Task.WhenAll(paths.Select((path, index) =>
                Guard(() => Open(path, activate: index == 0 && request.Length > 0), this)));
            restoring = false;
            if (first) RememberProjects();
            if (first && request.Length == 0) ShowNextWorkspace();
            RebuildHeader();
            if (first && request.Length == 0) _ = RestoreLastClient();
        }
        finally { restoring = false; launches.Release(); }
    }
}
