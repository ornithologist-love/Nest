namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView : UserControl, IDisposable
{
    readonly MainWindow host;
    public Root Primary => Roots[0];
    public Root Target { get; private set; }
    public List<Root> Roots { get; } = [];
    public bool Busy { get; private set; }
    bool disposed, refreshPending, fullPending;
    bool detailsRequested;
    Task? refreshing;
    readonly TextBlock status = Label("", Dim, 12), location = Label("", Dim, 12), progress = Label("", Jade, 12);
    readonly Border banner = new(), left = new(), bottom = new(), right = new(), documents = new();
    readonly Grid main, center;
    readonly Dictionary<string, Button> rail = [];
    readonly GridSplitter leftSplitter = Divider(), rightSplitter = Divider(), bottomSplitter = Divider(false);
    string? leftKey = Settings.GetString("left.panel") ?? "commit";
    string? bottomKey;
    double leftWidth = Settings.GetDouble("left.width", 328);
    double rightWidth = Settings.GetDouble("right.width", 340);
    double bottomHeight = Settings.GetDouble("bottom.height", 295);
    bool logBelow = Settings.GetBool("log.bottom");
    string RootKey => "roots." + Primary.Folder;

    public WorkspaceView(MainWindow window, Root primary)
    {
        host = window;
        Roots.Add(primary);
        Target = primary;
        var topRail = Stack(5,
            Rail("commit", IconId.Commit, Tr("toolwindow.commit") + "   Alt+0", () => Left("commit")),
            Rail("branches", IconId.Branch, Tr("git.action.branches"), () => Left("branches")),
            Rail("project", IconId.Folder, Tr("toolwindow.project") + "   Alt+1", () => Left("project")),
            Rail("stash", IconId.Tray, Tr("workspace.stashesAndShelf"), () => Left("stash")));
        var lowerRail = Stack(5,
            Rail("console", IconId.Menu, Tr("console.menu"), () => Bottom("console")),
            Rail("worktrees", IconId.OpenWindow, Tr("git.tab.worktrees"), () => Bottom("worktrees")),
            Rail("log", IconId.Branch, Tr("toolwindow.git") + "   Alt+9", ToggleLog));
        var tools = Pad(Rows("Auto,*,Auto", topRail, new Border(), lowerRail), 5, 5, Tone("NavBgBrush"));
        tools.BorderBrush = Rule;
        tools.BorderThickness = new(0, 0, 1, 0);
        var ai = Rail("ai", IconId.Sparkles, Tr("toolwindow.aiReview"), () => ShowAI(!right.IsVisible));
        ai.VerticalAlignment = V.Top;
        center = Rows("*,Auto,Auto", documents, bottomSplitter, bottom);
        main = Columns("Auto,Auto,*,Auto,Auto", left, leftSplitter, center, rightSplitter, right);
        main.ColumnDefinitions[2].MinWidth = 300;
        main.SizeChanged += (_, _) => FitSidebars();
        center.SizeChanged += (_, _) => FitBottom();
        right.IsVisible = rightSplitter.IsVisible = false;
        bottom.IsVisible = bottomSplitter.IsVisible = false;
        leftSplitter.DragCompleted += (_, _) => Settings.Set("left.width", leftWidth = left.Bounds.Width);
        rightSplitter.DragCompleted += (_, _) => Settings.Set("right.width", rightWidth = right.Bounds.Width);
        bottomSplitter.DragCompleted += (_, _) => Settings.Set("bottom.height", bottomHeight = bottom.Bounds.Height);
        var footer = Columns("*,Auto,Auto", status, Pad(progress, 16, 0), location);
        var statusBar = Pad(footer, 14, 0, Chrome);
        statusBar.BorderBrush = Rule;
        statusBar.BorderThickness = new(0, 1, 0, 0);
        Content = Rows("Auto,*,27", banner,
            Columns("Auto,*,Auto", tools, main, Pad(ai, 5, 4, Chrome)), statusBar);
        BuildCommit();
        BuildLog();
        BuildDocuments();
        if (leftKey == "") leftKey = null;
        Left(leftKey, true);
        if (logBelow) Bottom("log", true);
        Notice(primary.Folder);
    }

    Button Rail(string key, IconId icon, string title, Action action)
    {
        var button = Tool(icon, title, action, 19);
        button.Height = button.Width = 30;
        return rail[key] = button;
    }
    void HighlightRail()
    {
        foreach (var (key, b) in rail)
            b.Background = key == leftKey || key == bottomKey || key == "ai" && right.IsVisible ||
                key == "log" && !logBelow && activeDoc == null ? Hover : Brushes.Transparent;
    }

    void FitSidebars()
    {
        double space = Math.Max(0, main.Bounds.Width - 310);
        if (space < 435) return;
        double l = left.IsVisible ? Math.Clamp(leftWidth, 195, space) : 0;
        double r = right.IsVisible ? Math.Clamp(rightWidth, 240, space) : 0;
        if (l + r > space)
        {
            var budget = space - 435;
            double portion = (l - 195) / (l + r - 435);
            l = 195 + Math.Round(budget * portion);
            r = space - l;
        }
        main.ColumnDefinitions[0].Width = new(l);
        main.ColumnDefinitions[4].Width = new(r);
    }

    void FitBottom()
    {
        if (bottom.IsVisible && center.Bounds.Height > 0)
            center.RowDefinitions[2].Height = new(Math.Clamp(bottomHeight, 120, Math.Max(120, center.Bounds.Height - 160)));
    }

    void Left(string? key, bool force = false)
    {
        if (!force && key == leftKey) key = null;
        leftKey = key;
        if (left.Child is Border oldPanel) oldPanel.Child = null;
        left.Child = null;
        left.IsVisible = leftSplitter.IsVisible = key != null;
        var column = main.ColumnDefinitions[0];
        column.MinWidth = key == null ? 0 : 195;
        column.Width = new(key == null ? 0 : Math.Min(leftWidth, Math.Max(230, host.Width * .4)));
        FitSidebars();
        if (key != null) left.Child = Card(key switch
        {
            "project" => ProjectPanel(),
            "branches" => BranchPanel(),
            "stash" => StashPanel(),
            _ => commitPanel,
        });
        HighlightRail();
    }
    void Bottom(string key, bool force = false)
    {
        bottomKey = key == bottomKey && !force ? null : key;
        if (bottom.Child is Border { Child: Grid prior }) prior.Children.Clear();
        bottom.Child = null;
        bottom.IsVisible = bottomSplitter.IsVisible = bottomKey != null;
        var row = center.RowDefinitions[2];
        row.MinHeight = bottomKey == null ? 0 : 120;
        row.Height = new(bottomKey == null ? 0 : Math.Min(bottomHeight, Math.Max(180, host.Height * .65)));
        FitBottom();
        if (bottomKey != null)
        {
            var bar = Line(5);
            foreach (var (id, name) in new[] { ("log", Tr("toolwindow.git")), ("worktrees", Tr("git.tab.worktrees")), ("console", Tr("console.menu")) })
            {
                if (id == "log" && !logBelow) continue;
                var b = Flat(name, () => Bottom(id, true));
                if (id == key) b.Background = Hover;
                bar.Children.Add(b);
            }
            Control panel = key switch { "log" => logPanel, "worktrees" => WorktreePanel(), _ => ConsolePanel() };
            bottom.Child = Card(Rows("Auto,*", Bar(Columns("*,Auto", bar,
                Tool(IconId.Close, Tr("ai.hide"), () => Bottom(key)))), panel));
        }
        HighlightRail();
    }

    void ToggleLog()
    {
        if (logBelow) Bottom("log");
        else SelectDocument(null);
    }
    void ShowLog()
    {
        if (logBelow) Bottom("log", true);
        else SelectDocument(null);
    }
    void SetLogLocation(bool below)
    {
        if (below == logBelow) return;
        if (bottomKey == "log") Bottom("log");
        documentBody.Child = null;
        logBelow = below;
        Settings.Set("log.bottom", below);
        SelectDocument(activeDoc);
        ShowLog();
    }
    public async Task Load()
    {
        var saved = Settings.GetStringList(RootKey);
        foreach (var path in saved)
        {
            try { await Attach(path); }
            catch (CoreException e) { Notice(L10n.Message(e), true); }
        }
        if (!disposed) await Refresh(false);
    }

    // The overview only needs status. Don't populate commit history or restore
    // editors for every linked checkout on launch.
    public async Task LoadDetailsOnce()
    {
        if (detailsRequested || disposed) return;
        detailsRequested = true;
        await Refresh();
        if (!disposed && Target == Primary && openDocs.Count == 0) await RestoreEditors();
    }

    async Task Attach(string folder)
    {
        var root = await Task.Run(() => new Root(Repository.Open(folder)));
        if (disposed || host.FindRoot(root.Folder) != null) root.Dispose();
        else Roots.Add(root);
    }

    void Notice(string message, bool error = false)
    {
        status.Text = message.ReplaceLineEndings("  ");
        ToolTip.SetTip(status, message);
        status.Foreground = error ? Red : Dim;
    }

    public Task Refresh(bool full = true)
    {
        if (disposed) return Task.CompletedTask;
        refreshPending = true;
        fullPending |= full;
        if (Busy) return Task.CompletedTask;
        if (refreshing is { IsCompleted: false }) return refreshing;
        return refreshing = RefreshLoop();
    }
    async Task RefreshLoop()
    {
        try
        {
            while (refreshPending && !Busy && !disposed)
            {
                progress.Text = Tr("p4.changes.refreshing");
                var full = fullPending;
                refreshPending = fullPending = false;
                var batch = Roots.ToArray();
                var includeDetails = detailsRequested;
                var changed = await Task.WhenAll(batch.Select(root => root.Refresh(full, includeDetails, () =>
                {
                    if (!disposed && Roots.Contains(root)) host.ReviewChanged(root);
                })));
                if (disposed) return;
                foreach (var root in batch.Where(Roots.Contains))
                {
                    try { root.Watch(force => _ = Guard(() => Refresh(force), host)); }
                    catch (IOException error) { Notice(error.Message, true); }
                }
                if (!includeDetails) continue;
                if (changed.Any(v => v.Working))
                {
                    UpdateBanner();
                    UpdateChanges();
                }
                if (leftKey == "project") RefreshTree();
                if (changed.Any(v => v.Refs))
                {
                    host.RebuildHeader();
                    if (leftKey is "branches" or "stash") Left(leftKey, true);
                    if (bottomKey == "worktrees") Bottom("worktrees", true);
                    await LoadLog();
                }
                await RefreshEditors();
                if (bottomKey == "console") ReloadConsole();
            }
        }
        finally { if (!Busy) progress.Text = ""; }
    }

    // Serialize mutations per workspace. Refresh once after success, conflict or a partial multi-root operation.
    async Task Run(string title, Func<Task> work, bool full = true)
    {
        if (Busy || disposed) return;
        Busy = true;
        CommitState();
        progress.Text = title + "…";
        try
        {
            if (refreshing is { IsCompleted: false }) await refreshing;
            Notice(title);
            await work();
        }
        catch (Exception ex)
        {
            Notice(L10n.Message(ex), true);
            throw;
        }
        finally
        {
            Busy = false;
            CommitState();
            progress.Text = "";
            await Guard(() => Refresh(full), host);
        }
    }
    Task Change(Root root, string title, Action<Repository> work) =>
        Run(title, async () =>
        {
            await Task.Run(() => work(root.Repo));
            Notice(title + "   ·   " + root.Name + "   ✓");
        });

    void UpdateBanner()
    {
        var issue = Target.State.State != RepositoryState.Normal || Target.State.Changes.Any(c => c.Conflict != null) ? Target : null;
        if (issue != null)
        {
            var bar = Line(9, Label($"{issue.Name}    {RepoStateLabel(issue.State.State)}", Yellow, 13, true));
            if (issue.State.Changes.Any(c => c.Conflict != null))
                bar.Children.Add(Btn(Tr("git.action.resolveConflicts"), () => Conflicts(issue), true));
            if (issue.State.State != RepositoryState.Normal)
            {
                bar.Children.Add(Btn(Tr("menu.continue"), () => Continue(issue)));
                bar.Children.Add(Btn(Tr("menu.abort"), () => Abort(issue)));
            }
            banner.Child = Pad(bar, 45, 5);
        }
        else banner.Child = null;
    }

    async Task AddRoot(string? path = null)
    {
        path ??= await Forms.Folder(host);
        if (path == null || Busy) return;
        await Attach(path);
        Settings.Set(RootKey, Roots.Skip(1).Select(r => r.Folder));
        await Refresh();
    }

    async Task ManageRoots()
    {
        var candidates = await Task.Run(() => Primary.Repo.NestedRepositories(4));
        if (disposed) return;
        var modules = candidates.Where(x => x.IsSubmodule).Select(x => x.Path).ToHashSet(Paths);
        var selected = Roots.ToDictionary(r => r, r => Check(r.Folder, true));
        selected[Primary].IsEnabled = false;
        var others = candidates.Where(n => !Roots.Any(r => RecentProjects.SamePath(r.Folder, n.Path)))
            .ToDictionary(x => x, x => Check(x.RelativePath));
        var sync = Check(Tr("workspace.synchronizeBranchOperations"), Settings.GetBool("sync", false));
        var additions = new Dictionary<string, CheckBox>(Paths);
        var extra = Stack(6);
        var add = Btn(Tr("workspace.menu.add"), async () =>
        {
            if (Active is not { } win || await Forms.Folder(win) is not string folder) return;
            var box = Check(folder, true);
            if (additions.ContainsKey(folder)) return;
            additions[folder] = box;
            extra.Children.Add(box);
        });
        var body = Stack(10, Label(Tr("workspace.mainRepository"), Ink, 13, true), selected[Primary]);
        void Group(string title, bool isModule)
        {
            var boxes = selected.Where(p => p.Key != Primary && modules.Contains(p.Key.Folder) == isModule).Select(p => p.Value)
                .Concat(others.Where(p => p.Key.IsSubmodule == isModule).Select(p => p.Value)).ToArray();
            if (boxes.Length > 0) body.Children.Add(Stack(5, Label(title, Ink, 13, true), Stack(4, boxes)));
        }
        Group(Tr("submodules.title"), true);
        Group(Tr("workspace.independentRepositories"), false);
        body.Children.Add(Stack(9, extra, add, sync, Wrap(Tr("workspace.uncheckingOnlyDetachesARepository"), Dim)));
        if (!await Forms.Show(host, Tr("workspace.menu.manage"), body, width: 680) || Busy) return;
        Settings.Set("sync", sync.IsChecked == true);
        foreach (var (r, box) in selected)
        {
            if (box.IsChecked == true || r == Primary) continue;
            if (!await host.ConfirmReviewEdits(SourceID(r)) || !await CloseDocuments(r)) return;
            if (Target == r) SwitchRepository(Primary);
            drafts.Remove(r);
            Roots.Remove(r);
            host.ForgetRoot(r);
            r.Dispose();
        }
        foreach (var (repo, check) in others) if (check.IsChecked == true) await Attach(repo.Path);
        foreach (var (path, check) in additions) if (check.IsChecked == true) await Attach(path);
        Settings.Set(RootKey, Roots.Skip(1).Select(r => r.Folder));
        await Refresh();
    }

    public async Task<bool> CanClose()
    {
        if (Busy) return false;
        if (!detailsRequested) return true;
        if (!await ConfirmEditors()) return false;
        if ((completion != null || messageTask != null) && !await Forms.Confirm(host, Tr("workspace.stopReview"),
            Tr("workspace.stopTheReviewAndClose"))) return false;
        Settings.Set("left.panel", leftKey ?? "");
        SaveSession();
        return true;
    }
    public void Dispose()
    {
        disposed = true;
        StopAI();
        DisposeEditors();
        foreach (var root in Roots) root.Dispose();
    }
}
