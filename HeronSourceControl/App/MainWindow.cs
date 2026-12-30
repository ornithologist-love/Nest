using Avalonia.Interactivity;
using HeronUAssetDiff;
using Heron.ClientFramework.Shell;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow : ShellWindow
{
    readonly List<WorkspaceView> tabs = [];
    readonly Border main = new(), header = new(), projects = new();
    readonly TextBlock activity = Label("", Jade, 12);
    WorkspaceView? current;
    readonly SemaphoreSlim repositoryOpens = new(1);
    bool closing;
    int loadingProjects;
    bool opening => loadingProjects != 0 || repositoryOpens.CurrentCount == 0;
    public MainWindow(string[] args)
    {
        Title = AppInfo.ProductName;
        Width = Settings.GetDouble("width", 1400);
        Height = Settings.GetDouble("height", 875);
        MinWidth = 930;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Chrome;
        Foreground = Ink;
        TitleContent = header;
        ShowThemeButton = false;
        Win32Properties.SetNonClientHitTestResult(header, Win32Properties.Win32HitTestValue.Client);
        SizeChanged += (_, _) => header.MaxWidth = Math.Max(280, ClientSize.Width - 340);
        BuildReview();
        PageContent = WithDropdowns(Rows("Auto,*", projects, main));
        Opened += async (_, _) =>
        {
            if (Settings.GetBool("maximized")) WindowState = WindowState.Maximized;
            RebuildHeader();
            DesktopInstance.AttachReceiver(this, async request => await Guard(() => DispatchLaunch(request), this));
            await Guard(() => DispatchLaunch(args), this);
        };
        Deactivated += (_, _) => perforce?.CancelTabDrag();
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            DesktopInstance.DetachReceiver();
            DisposeReview();
            foreach (var page in p4Pages.Values) page.Dispose();
            HeronSourceControl.Perforce.P4TransportEnvironment.DisposeDefault();
            foreach (var tab in tabs) tab.Dispose();
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (e.Handled) return;
            var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
            if (paths.Length == 0) return;
            if (paths is [var file] && current != null && Path.GetExtension(file) is ".patch" or ".diff")
                await Guard(() => current.ApplyPatch(file), this);
            else if (App.TryPrepareLaunch(paths, out var request))
                await Guard(() => DispatchLaunch(request), this);
        });
    }

    async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (closing) return;
        e.Cancel = true;
        if (opening || tabs.Any(t => t.Busy) || clients.Any(c => c.Reverting))
        {
            await Forms.Alert(this, AppInfo.ProductName, T("正在执行操作，请完成后再关闭。", "An operation is still running."));
            return;
        }
        foreach (var tab in tabs.ToArray())
            if (!await tab.CanClose()) return;
        if (!await ConfirmReviewEdits()) return;
        if (!await CanCloseP4Editors()) return;
        Settings.Set("maximized", WindowState == WindowState.Maximized);
        if (WindowState == WindowState.Normal)
        {
            Settings.Set("width", Width);
            Settings.Set("height", Height);
        }
        closing = true;
        Dispatcher.UIThread.Post(Close);
    }

    public async Task CloseProject(WorkspaceView workspace)
    {
        if (workspace.Busy || !await workspace.CanClose()) return;
        foreach (var root in workspace.Roots)
            if (!await ConfirmReviewEdits(WorkspaceView.SourceID(root))) return;
        tabs.Remove(workspace);
        foreach (var root in workspace.Roots) ForgetRoot(root);
        RememberProjects();
        if (current == workspace) ShowNextWorkspace();
        else RebuildHeader();
        workspace.Dispose();
    }

    internal Root? FindRoot(string folder) =>
        tabs.SelectMany(t => t.Roots).FirstOrDefault(r => RecentProjects.SamePath(r.Folder, folder));

    internal void ShowRepository(Root root)
    {
        var page = tabs.First(t => t.Roots.Contains(root));
        page.SelectRoot(root);
        ShowProject(page);
    }

    public void ShowProject(WorkspaceView? page)
    {
        if (page == null) { ShowHome(); return; }
        HideDropdown();
        current = page;
        main.Child = page;
        RebuildHeader();
        _ = Guard(page.LoadDetailsOnce, this);
    }

    IEnumerable<Control> ProjectMenu()
    {
        yield return Item(T("我的变更", "My changes"), ShowHome, true, "Ctrl+1");
        yield return Item(T("打开 Git 仓库…", "Open Git repository…"), OpenPicker, true, "Ctrl+O");
        yield return Item(T("添加 P4 工作区…", "Add P4 workspace…"), () => PickClient(addSource));
        yield return Item(Tr("welcome.new"), InitRepo);
        yield return Item(Tr("welcome.clone"), Clone);
        yield return Item(T("P4 变更列表和文件历史", "P4 changelists and file history"), () => ShowPerforce([]), true, "Ctrl+D2");
        yield return Item(T("查看或对比文件…", "View or compare files…"), PickComparison, true, "Ctrl+Shift+O");
        if (RecentProjects.Paths.Count == 0) yield break;
        yield return new Separator();
        foreach (var path in RecentProjects.Paths.Take(12))
            yield return Item(Path.GetFileName(path) + "    " + path, () => Open(path));
    }

    IEnumerable<Control> MainMenu()
    {
        var file = ProjectMenu().Take(6).ToList();
        if (current is { } page)
        {
            file.Add(new Separator());
            file.Add(Item(Tr("menu.file.save"), page.SaveActive, page.CanSave, "Ctrl+S"));
            file.Add(Item(Tr("menu.file.closeTab"), page.CloseActive, true, "Ctrl+W"));
            file.Add(Item(Tr("menu.file.closeProject"), () => CloseProject(page), true, "Ctrl+Shift+W"));
        }
        file.Add(new Separator());
        file.Add(Item(Tr("menu.app.settings"), Preferences, true, "Ctrl+Alt+S"));
        file.Add(Item(Tr("menu.file.exit"), Close));
        yield return Sub(Tr("menu.file"), [.. file]);
        if (current != null)
        {
            yield return Sub(Tr("menu.edit"), [.. current.EditMenu()]);
            yield return Sub(Tr("menu.view"), [.. current.ViewMenu()]);
            yield return Sub("Git", [.. current.GitMenu()]);
        }
        yield return Item(Tr("menu.app.about", AppInfo.ProductName), async () =>
        {
            var git = await Task.Run(CoreApi.GitInfo);
            await Forms.Alert(this, AppInfo.ProductName, $"{AppInfo.ProductName}   ·   {CoreApi.CoreVersion()}\nGit {git.Version}\n{git.Path}");
        });
    }

    async Task FindAction()
    {
        static IEnumerable<MenuItem> Walk(IEnumerable<Control> items)
        {
            foreach (var item in items.OfType<MenuItem>().Where(i => i.IsEnabled))
            {
                if (item.ItemCount == 0) yield return item;
                else foreach (var child in Walk(item.Items.OfType<Control>())) yield return child;
            }
        }
        var choice = await Forms.Pick(this, T("搜索操作", "Find action"), Walk(MainMenu()),
            x => x.Header + "   " + x.InputGesture);
        if (choice != null) choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    async void Keys(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (dropdown != null)
        {
            if (e.Key == Key.Escape) { e.Handled = true; HideDropdown(true); }
            return;
        }
        var mod = e.KeyModifiers;
        if (OperatingSystem.IsMacOS() && mod.HasFlag(KeyModifiers.Meta))
            mod = (mod & ~KeyModifiers.Meta) | KeyModifiers.Control;
        if (InReview && ActiveReview?.HandleKey(e, mod) == true) { e.Handled = true; return; }
        if (InPerforce && mod == KeyModifiers.Control && e.Key is Key.D0 or Key.D1 or Key.D2)
        {
            perforce!.HandleShortcut(e);
            return;
        }
        if (current?.HandleAssetShortcut(e) == true) { e.Handled = true; return; }
        Func<Task>? op = (mod, e.Key) switch
        {
            (KeyModifiers.Control, Key.D1) => Sync(ShowHome),
            (KeyModifiers.None, Key.F5) when InReview => RefreshAll,
            (KeyModifiers.Control | KeyModifiers.Shift, Key.W) when clients.FirstOrDefault(c => c.ID == ActiveWorkspace) is { } client => () => RemoveClient(client),
            (KeyModifiers.Control, Key.D2) => () => ShowPerforce([]),
            (KeyModifiers.Control | KeyModifiers.Shift, Key.O) => PickComparison,
            (KeyModifiers.Control, Key.O) => OpenPicker,
            (KeyModifiers.Control | KeyModifiers.Alt, Key.S) => Preferences,
            (KeyModifiers.Control | KeyModifiers.Shift, Key.W) when current != null => () => CloseProject(current),
            (KeyModifiers.Control | KeyModifiers.Shift, Key.A) => FindAction,
            _ => current?.Shortcut(e.Key, mod),
        };
        if (op == null)
        {
            if (InPerforce) perforce!.HandleShortcut(e);
            return;
        }
        e.Handled = true;
        await Guard(op, this);
    }

    Control Welcome()
    {
        bool hasRecent = RecentProjects.Paths.Count != 0;
        var search = Input(Tr("welcome.search.placeholder"));
        search.IsVisible = hasRecent;
        var recent = List<string>(path => Pad(Columns("36,*", Icons.Create(IconId.Folder, 20, Jade),
            Stack(2, Label(Path.GetFileName(path), Ink, 14, true), Label(path, Dim, 12))), 10, 8));
        void Filter() => recent.ItemsSource = RecentProjects.Paths.Where(p =>
            p.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
        Filter();
        search.TextChanged += (_, _) => Filter();
        UI.Activate<string>(recent, path => Open(path));
        MenuFor(recent, () => recent.SelectedItem is string p ?
        [
            Item(Tr("welcome.recent.open"), () => Open(p)),
            Item(Tr("welcome.recent.reveal"), () => Reveal(p)),
            Item(Tr("welcome.recent.remove"), () =>
            {
                RecentProjects.Remove(p);
                if (RecentProjects.Paths.Count == 0) ShowProject(null);
                else { Filter(); RebuildHeader(); }
            }),
        ] : []);
        Button ActionButton(IconId icon, string title, Func<Task> run, bool primary = false)
        {
            var button = Btn(title, run, primary);
            IBrush text = primary ? OnAccent : Ink;
            button.Content = Line(7, Icons.Create(icon, 16, text), Label(title, text, 13));
            button.Height = 36;
            button.Padding = new(14, 4);
            return button;
        }
        var p4 = ActionButton(IconId.Module, T("添加 P4 工作区", "Add P4 workspace"), () => Task.CompletedTask);
        p4.Click += (_, _) => PickClient(p4);
        var actions = Line(10, ActionButton(IconId.Folder, T("打开 Git 仓库", "Open Git repository"), OpenPicker, true),
            p4, ActionButton(IconId.Branch, Tr("welcome.clone"), Clone));
        var warning = Wrap("", Yellow);
        warning.IsVisible = false;
        _ = CheckGit();
        async Task CheckGit()
        {
            try { await Task.Run(CoreApi.GitInfo); }
            catch (CoreException e)
            {
                warning.Text = L10n.Message(e) + "   ·   " + Tr("menu.app.settings") + "    Ctrl+Alt+S";
                warning.IsVisible = true;
            }
        }
        var logo = new Image { Source = ShellBranding.TitleIcon, Width = 42, Height = 42 };
        var brand = Line(12, logo, Label(AppInfo.ProductName, Ink, 26, true));
        if (!hasRecent)
        {
            var hint = Label(T("将仓库文件夹拖到窗口，或按 Ctrl+O 打开", "Drop a repository here or press Ctrl+O to open one"), Dim);
            actions.HorizontalAlignment = brand.HorizontalAlignment = hint.HorizontalAlignment = H.Center;
            var start = Card(Pad(Stack(22, brand, actions, hint, warning), 48, 42));
            start.HorizontalAlignment = H.Center;
            start.VerticalAlignment = V.Center;
            return start;
        }
        var head = Stack(14, brand, actions, warning, search);
        var panel = Rows("Auto,*", head, Card(recent));
        panel.RowSpacing = 14;
        panel.MaxWidth = 690;
        panel.MaxHeight = Math.Clamp(202 + RecentProjects.Paths.Count * 56, 288, 620);
        var card = Card(Pad(panel, 28, 22));
        card.Margin = new(34);
        card.MaxWidth = 746;
        card.MaxHeight = panel.MaxHeight + 44;
        return card;
    }

    public static void Reveal(string path)
    {
        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (dir != null && Directory.Exists(dir))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }
    public async Task OpenPicker()
    {
        if (await Forms.Folder(this, Tr("welcome.open")) is string folder) await Open(folder);
    }
    async Task InitRepo()
    {
        if (await Forms.Folder(this, Tr("welcome.new")) is not string folder) return;
        if (Directory.Exists(Path.Combine(folder, ".git"))) { await Open(folder); return; }
        if (await Forms.Confirm(this, Tr("welcome.new"), "git init\n" + folder))
            await Open(folder, () => Repository.Init(folder));
    }
    async Task Clone()
    {
        var url = Input("URL");
        var destination = Input(T("本地目录", "Directory"));
        string auto = "";
        url.TextChanged += (_, _) =>
        {
            if (destination.Text != auto || Empty(url.Text) is not string source) return;
            var name = CoreApi.CloneDirectoryName(source);
            auto = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), name);
            destination.Text = auto;
        };
        if (!await Forms.Show(this, Tr("clone.title"), Stack(10, Forms.Field("URL", url),
            Forms.Field(T("目录", "Directory"), Forms.PathField(destination))), Tr("clone.confirm"), 580,
            focus: url, validate: () =>
            {
                var dir = Empty(destination.Text);
                if (dir == null || Empty(url.Text) == null) return T("请填写地址和目录", "Enter the URL and directory");
                if (!Path.IsPathFullyQualified(dir)) return T("请输入绝对路径", "Use an absolute path");
                return File.Exists(dir) || Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()
                    ? Tr("clone.error.exists") : null;
            })) return;
        string source = url.Text!.Trim(), to = destination.Text!.Trim();
        await Open(to, () => CoreApi.CloneRepository(source, to));
    }

    public async Task Open(string path, Func<Repository>? create = null, bool activate = true)
    {
        WorkspaceView? page = null;
        await repositoryOpens.WaitAsync();
        try
        {
            if (closing) return;
            activity.Text = T("正在打开仓库…", "Opening repository…");
            var root = await Task.Run(() => new Root(create?.Invoke() ?? Repository.Open(Path.GetFullPath(path))));
            var existing = FindRoot(root.Folder);
            if (existing != null)
            {
                root.Dispose();
                if (activate) ShowRepository(existing);
                return;
            }
            page = new WorkspaceView(this, root);
            tabs.Add(page);
            RecentProjects.Add(root.Folder);
            RememberProjects();
            ReviewChanged(page.GitSource(root));
            if (activate) ShowProject(page);
            else if (!InReview && main.Child == null) ShowHome();
            loadingProjects++;
        }
        finally
        {
            repositoryOpens.Release();
            if (!opening) activity.Text = "";
        }
        try { await page.Load(); }
        finally
        {
            loadingProjects--;
            if (!opening) activity.Text = "";
        }
    }
}
