namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    readonly Dictionary<Root, (string? Message, bool Amend, string? Before, string? Prefill, string? Filter)> drafts = [];

    public Control RepositoryBar()
    {
        var selectors = Line(3);
        var branchName = Label(Target.Branch, Ink, 13, true);
        branchName.MaxWidth = 185;
        var branch = branchAnchor = Flat("", BranchesPopup);
        branch.Content = Line(6, Icons.Create(IconId.Branch, 15, Jade), branchName,
            Icons.Create(IconId.ChevronDown, 12, Dim));
        Tip(branch, Target.Folder + "\n" + Target.Branch);
        var nav = Line(4);
        var modules = Primary.Modules.Where(m => m.State != SubmoduleState.Uninitialized &&
            !Roots.Any(r => RecentProjects.SamePath(r.Folder, Primary.Resolve(m.Path)))).ToArray();
        if (Roots.Count + modules.Length > 1)
        {
            void Add(string title, string path, bool module, bool active, Func<Task> go)
            {
                var button = Tip(Flat("", go), (module ? T("子模块", "Submodule") : T("仓库", "Repository")) + "   " + path);
                var name = Label(title, active ? Ink : Dim, 13, active);
                name.MaxWidth = 132;
                button.Content = Line(5, Icons.Create(module ? IconId.Module : IconId.Folder, 15, active ? Jade : Dim), name);
                button.Background = active ? Selection : Brushes.Transparent;
                selectors.Children.Add(button);
            }
            foreach (var root in Roots)
            {
                var module = root.Superproject != null;
                Add(root.Name, root.Folder, module, root == Target, Sync(() => SwitchRepository(root)));
            }
            foreach (var m in modules)
                Add(Path.GetFileName(m.Path), Primary.Resolve(m.Path), true, false, () => OpenModule(Primary, m.Path));
            var tabs = Scroll(selectors, true);
            tabs.MaxWidth = 320;
            nav.Children.Add(tabs);
            nav.Children.Add(SeparatorLine());
        }
        nav.Children.Add(branch);
        var state = Target.State.Branch;
        if (state.Behind != 0) nav.Children.Add(Tip(Label($"↓{state.Behind}", Jade, 12), T("待拉取", "Incoming")));
        if (state.Ahead != 0) nav.Children.Add(Tip(Label($"↑{state.Ahead}", Green, 12), T("待推送", "Outgoing")));
        nav.Children.Add(SeparatorLine());
        Button ActionButton(IconId icon, string name, Func<Task> go)
        {
            var b = Tip(Flat("", go), Target.Name + "   ·   " + name);
            b.Content = Line(6, Icons.Create(icon, 15, Dim), Label(name, Ink, 12));
            return b;
        }
        nav.Children.Add(ActionButton(IconId.Fetch, T("抓取", "Fetch"), FetchCurrent));
        nav.Children.Add(ActionButton(IconId.Update, T("拉取", "Pull"), UpdateCurrent));
        nav.Children.Add(ActionButton(IconId.Push, T("推送", "Push"), PushCurrent));
        var other = Line(3, ActionButton(IconId.History, T("历史", "History"), Sync(ShowLog)),
            ActionButton(IconId.Module, T("子模块", "Submodules"), Submodules),
            ActionButton(IconId.OpenWindow, T("工作树", "Worktrees"), Sync(() => Bottom("worktrees"))),
            ActionButton(IconId.Tray, T("贮藏", "Stash"), Sync(() => OpenStash(false))),
            SeparatorLine(), Tool(IconId.Refresh, Tr("git.action.refresh") + "   F5", () => Refresh()));
        var toolbar = Columns("*,Auto", Scroll(nav, true), other);
        toolbar.SizeChanged += (_, _) =>
        {
            var slim = toolbar.Bounds.Width < 1100;
            foreach (var button in other.Children.OfType<Button>().Where(b => b.Content is StackPanel))
                ((StackPanel)button.Content!).Children[1].IsVisible = !slim;
            foreach (var button in nav.Children.OfType<Button>().Where(b => b != branch))
                ((StackPanel)button.Content!).Children[1].IsVisible = toolbar.Bounds.Width >= 940;
        };
        return new Border { Background = Chrome, Child = Pad(toolbar, 11, 5), BorderBrush = Rule, BorderThickness = new(0, 0, 0, 1) };

        static Border SeparatorLine() => new() { Width = 1, Height = 16, Margin = new(6,0), Background = Rule };
    }

    void SwitchRepository(Root root)
    {
        if (root == Target) { ShowLog(); return; }
        SelectRoot(root);
        if (Target == root) ShowLog();
    }

    public void SelectRoot(Root root)
    {
        if (!Roots.Contains(root) || root == Target) return;
        ++indexVersion;
        drafts[Target] = (message.Text, amend.IsChecked == true, beforeAmend, prefill, fileFilter.Text);
        Target = root;
        var saved = drafts.GetValueOrDefault(root);
        (beforeAmend, prefill) = (saved.Before, saved.Prefill);
        amend.IsChecked = saved.Amend;
        message.Text = saved.Message ?? "";
        fileFilter.Text = saved.Filter ?? "";
        fileFilter.IsVisible = Empty(saved.Filter) != null;
        fileQuery.ClearFolds();
        changes.SelectedItem = null;
        UpdateChanges();
        ResetHistory();
        host.RebuildHeader();
        UpdateBanner();
        if (leftKey is "branches" or "stash" or "project") Left(leftKey, true);
        if (bottomKey == "worktrees") Bottom("worktrees", true);
        Notice(root.Folder);
    }

    async Task OpenModule(Root parent, string path)
    {
        var folder = parent.Resolve(path);
        var root = Roots.FirstOrDefault(r => RecentProjects.SamePath(r.Folder, folder));
        if (root == null)
        {
            if (host.FindRoot(folder) is { } existing)
            {
                host.ShowRepository(existing);
                return;
            }
            if (!Directory.Exists(Path.Combine(folder, ".git")) && !File.Exists(Path.Combine(folder, ".git")))
            {
                Notice(T("子模块尚未初始化。", "Submodule is not initialized."), true);
                return;
            }
            await AddRoot(folder);
            root = Roots.FirstOrDefault(r => RecentProjects.SamePath(r.Folder, folder));
        }
        if (root != null && !disposed) SwitchRepository(root);
    }

    Task ShowModuleChange(Entry file, Side side)
    {
        var root = file.Root;
        string id = side == Side.Worktree ? "worktree" : side == Side.Index ? "index" : "local";
        string title = Path.GetFileName(file.Path) + (side == Side.Index ? T(" · 已暂存", " · Staged") : T(" · 子模块", " · Submodule"));
        return LoadComparison(root, id, file.Path, title, () => ModuleVersions(file, side),
            (before, after) => ModuleComparison(root, file.Path, before, after,
            side == Side.Worktree ? T("暂存区", "Index") : "HEAD",
            side == Side.Index ? T("暂存区", "Index") : T("工作区", "Working Tree")), module: true);
    }

    static (string, string) ModuleVersions(Entry file, Side side)
    {
        var root = file.Root;
        var repo = root.Repo;
        var old = side == Side.Worktree ? repo.GitlinkAt(null, file.Path) :
            root.State.Branch.Oid == null ? null : repo.GitlinkAt("HEAD", file.Change.OrigPath ?? file.Path);
        var next = side == Side.Index ? repo.GitlinkAt(null, file.Path) :
            repo.Submodules().FirstOrDefault(m => m.Path == file.Path)?.Head;
        return (old ?? "", next ?? "");
    }

    Control ModuleComparison(Root root, string path, string before, string after, string leftTitle, string rightTitle,
        Func<Task>? show = null)
    {
        var open = Btn(T("打开子模块", "Open Submodule"), show ?? (() => OpenModule(root, path)), true);
        var heading = Columns("*,Auto", Line(9, Icons.Create(IconId.Module, 20, Jade), Label(path, Ink, 15, true)), open);
        Control Revision(string label, string hash, IBrush tone)
        {
            var id = new SelectableTextBlock { Text = Empty(hash) ?? "—", Foreground = tone, VerticalAlignment = V.Center, FontSize = 13 };
            return Pad(Columns("102,*", Label(label, Dim, 12), id), 12, 11, SectionFill);
        }
        var body = Stack(10, heading, Label(T("子模块指针", "Submodule commit"), Dim, 12),
            Revision(leftTitle, before, Red), Revision(rightTitle, after, Green));
        if (before == after) body.Children.Add(Wrap(T("指向同一提交，打开子模块查看内部更改。",
            "Both entries point to the same commit. Open the submodule to view local changes."), Dim));
        return Scroll(Pad(body, 18, 18));
    }
}
