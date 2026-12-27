namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    sealed record HeadItem(Root Owner, string Name, BranchRef? Branch, TagInfo? Tag, string Section);
    readonly HashSet<string> closedHeads = [];

    Button? branchAnchor;
    public Task BranchesPopup()
    {
        if (branchAnchor != null)
        {
            var input = Input(Tr("branches.search.placeholder"));
            host.ShowDropdown(branchAnchor, BranchPanel(input), input, 398);
        }
        return Task.CompletedTask;
    }

    Control BranchPanel(TextBox? dropdownInput = null)
    {
        var search = dropdownInput ?? Input(Tr("branches.search.placeholder"));
        Action? close = dropdownInput == null ? null : () => host.HideDropdown(true);
        var target = Target;
        var repo = Combo(Roots, Roots.IndexOf(target), r => r.Name);
        repo.IsVisible = dropdownInput == null && Roots.Count > 1;
        var panel = new Border();
        var list = List<HeadItem>(h =>
        {
            if (h.Section.Length > 0)
                return Pad(Line(6, Icons.Create(closedHeads.Contains(h.Section) ? IconId.ChevronRight : IconId.ChevronDown, 12),
                    Label(h.Section, Dim, 12, true)), 5, 6);
            var b = h.Branch;
            bool current = b?.IsCurrent == true;
            var icon = h.Tag != null ? IconId.Tag : current ? IconId.Target : IconId.Branch;
            var ahead = b is { Ahead: > 0 } ? $" ↑{b.Ahead}" : "";
            var behind = b is { Behind: > 0 } ? $" ↓{b.Behind}" : "";
            var info = b?.UpstreamGone == true ? Tr("branches.upstreamGone") : ahead + behind;
            var line = Columns("24,*,Auto", Icons.Create(icon, 15, current ? Green : Dim), Label(h.Name, current ? Green : Ink, 12, current),
                Label(info, Jade, 11));
            line.Height = 26;
            return Tip(line, (b?.Upstream ?? h.Name) + "\n" + (b?.Subject ?? h.Tag?.Message));
        });
        if (dropdownInput != null) list.Height = 8 * 26;
        var recent = Array.Empty<string>();
        void Render()
        {
            var rows = new List<HeadItem>();
            string term = search.Text ?? "";
            void Section(string label, IEnumerable<HeadItem> source)
            {
                var matches = source.Where(h => h.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0) return;
                rows.Add(new(target, "", null, null, label));
                if (term.Length > 0 || !closedHeads.Contains(label)) rows.AddRange(matches);
            }
            var heads = target.Branches.Select(b => new HeadItem(target, b.Name, b, null, "")).ToArray();
            if (term.Length == 0) Section(Tr("branches.section.recent"), recent.Select(name =>
                heads.FirstOrDefault(h => h.Name == name)).OfType<HeadItem>());
            Section(Tr("branches.section.local"), heads.Where(h => h.Branch!.Kind == BranchKind.Local));
            Section(Tr("branches.section.remote"), heads.Where(h => h.Branch!.Kind == BranchKind.Remote));
            Section(Tr("branches.section.tags"), target.Tags.Select(t => new HeadItem(target, t.Name, null, t, "")));
            list.ItemsSource = rows;
        }
        async Task Recent()
        {
            var owner = target;
            var names = await Task.Run(() => owner.Repo.RecentBranches(5));
            if (owner == target) { recent = names; Render(); }
        }
        repo.SelectionChanged += (_, _) =>
        {
            if (repo.SelectedItem is not Root r) return;
            target = r;
            recent = [];
            Render();
            _ = Guard(Recent, host);
        };
        search.TextChanged += (_, _) => Render();
        search.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Enter)) return;
            list.SelectedItem = list.Items.OfType<HeadItem>().FirstOrDefault(x => x.Section == "");
            list.Focus();
            if (e.Key == Key.Enter && list.SelectedItem is HeadItem h) Popup(list, HeadMenu(h, close));
            e.Handled = true;
        };
        MenuFor(list, () => list.SelectedItem is HeadItem { Section: "" } item ? HeadMenu(item, close) : []);
        void Select(HeadItem h, Control anchor)
        {
            if (h.Section != "")
            {
                if (!closedHeads.Remove(h.Section)) closedHeads.Add(h.Section);
                Render();
            }
            else if (close != null) Popup(anchor, HeadMenu(h, close));
            else SetRef(new(h.Owner, h.Branch?.FullRef ?? "refs/tags/" + h.Name, h.Name));
        }
        FileTree.Connect<HeadItem>(list, h => h.Section == "" ? 1 : 0, h => h.Section != "",
            h => closedHeads.Contains(h.Section), h =>
            {
                Select(h, list.ContainerFromItem(h) ?? list);
                return Task.CompletedTask;
            });
        var title = Columns("*,Auto", Label(Tr("git.action.branches").TrimEnd('…'), Ink, 13, true),
            Line(1, Tool(IconId.Plus, Tr("branches.action.new"), async () => { close?.Invoke(); await NewBranch(target); }),
                Tool(IconId.Tag, Tr("tag.new.menu"), async () => { close?.Invoke(); await NewTag(target); }),
                Tool(IconId.Refresh, Tr("git.action.fetch"), async () => { close?.Invoke(); await Fetch([target]); })));
        panel.Child = Rows("Auto,Auto,Auto,*", Bar(title), repo, Pad(search, 6, 6), list);
        Render();
        _ = Guard(Recent, host);
        return panel;
    }
    IEnumerable<Control> HeadMenu(HeadItem h, Action? close)
    {
        var root = h.Owner;
        var name = h.Name;
        var current = root.Branch;
        bool other = h.Branch?.IsCurrent != true;
        MenuItem Command(string title, Func<Task> action, bool enabled = true) =>
            Item(title, async () => { close?.Invoke(); await action(); }, enabled);
        yield return Command(Tr("branches.menu.checkout"), () => Checkout(root, name, h.Branch?.Kind), other);
        yield return Command(Tr("branches.menu.newFrom", name), () => NewBranch(root, name));
        yield return Command(T("在日志中显示", "Show in log"), Sync(() => SetRef(new(root, h.Branch?.FullRef ?? "refs/tags/" + name, name))));
        yield return Command(Tr("branches.menu.compare", current), () => Compare(root, name), other);
        yield return Command(Tr("branches.menu.showDiff"), () => CompareWorking(root, name));
        yield return Command(Tr("branches.menu.aiReview", current, name), () => Review(root, new ReviewScope.BranchCompare(name, "HEAD")), other);
        yield return new Separator();
        if (h.Tag != null)
        {
            yield return Command(T("推送标签…", "Push tag…"), () => RemoteTag(root, name, false));
            yield return Command(T("删除远程标签…", "Delete remote tag…"), () => RemoteTag(root, name, true));
            yield return Command(Tr("branches.menu.delete"), async () =>
            {
                if (await Forms.Confirm(host, Tr("tag.delete.title"), Tr("tag.delete.message", name)))
                    await Change(root, Tr("tag.delete.confirm"), r => r.DeleteTag(name));
            });
            yield break;
        }
        yield return Command(Tr("branches.menu.mergeInto", name, current),
            () => Integrate(root, Tr("branches.menu.mergeInto", name, current), r => r.MergeBranch(name)), other);
        yield return Command(Tr("branches.menu.rebaseOnto", current, name),
            () => Integrate(root, Tr("branches.menu.rebaseOnto", current, name), r => r.RebaseOnto(name)), other);
        if (h.Branch?.Kind == BranchKind.Local)
        {
            yield return Command(Tr("branches.menu.checkoutAndRebase", current),
                () => Integrate(root, Tr("branches.menu.checkoutAndRebase", current), r => r.CheckoutAndRebase(name, current)), other);
            yield return Command(Tr("branches.menu.update"), () => Change(root, Tr("branches.menu.update"), r => r.UpdateBranch(name)),
                h.Branch.Upstream != null);
            yield return Command(Tr("branches.menu.push"), () => Push(root, name));
            yield return Command(Tr("branches.menu.rename"), async () =>
            {
                if (await Forms.Ask(host, Tr("ops.rename.title"), name, name) is { } next && name != next)
                    await Change(root, Tr("ops.rename.confirm"), r => r.RenameBranch(name, next));
            });
        }
        yield return Command(Tr("branches.menu.delete"), () => DeleteBranch(root, h.Branch!), other);
    }

    async Task NewBranch(Root root, string? start = null)
    {
        var name = Input(T("分支名称", "Branch name"));
        var checkout = Check(Tr("ops.newBranch.checkout"), true);
        var sync = Check(T("在全部仓库新建分支", "Create in all roots"), Settings.GetBool("sync", false));
        sync.IsVisible = Roots.Count > 1 && start == null;
        if (!await Forms.Show(host, Tr("ops.newBranch.title"), Stack(10, Label(root.Name + "   /   " + (start ?? root.Branch)),
            name, checkout, sync), Tr("ops.newBranch.confirm"), focus: name,
            validate: () => Empty(name.Text) == null ? T("请输入分支名称", "Enter a branch name") : null)) return;
        var branch = name.Text!.Trim();
        var switchTo = checkout.IsChecked == true;
        var targets = sync.IsVisible && sync.IsChecked == true ? Roots.ToArray() : [root];
        await Run(Tr("ops.progress.newBranch", branch), async () =>
        {
            foreach (var r in targets)
            {
                if (!await Task.Run(() => r.Repo.IsValidBranchName(branch))) throw new InvalidOperationException(Tr("ops.validate.invalid", branch));
                if (r.Branches.Any(b => b.Kind == BranchKind.Local && b.Name == branch))
                    throw new InvalidOperationException(r.Name + "  " + Tr("ops.validate.exists", branch));
            }
            foreach (var r in targets) await Task.Run(() => r.Repo.CreateBranch(branch, start, switchTo));
            Notice(Tr("ops.newBranch.done", branch));
        });
    }
    async Task CheckoutRevision()
    {
        if (await Forms.Ask(host, Tr("ops.checkoutRevision.title"), Tr("ops.checkoutRevision.message")) is { } rev)
            await Checkout(Target, rev, null);
    }

    async Task Checkout(Root root, string name, BranchKind? kind)
    {
        var targets = new List<Root> { root };
        if (kind == BranchKind.Local && Settings.GetBool("sync", false))
            targets.AddRange(Roots.Where(r => r != root && r.Branches.Any(b => b.Kind == BranchKind.Local && b.Name == name && !b.IsCurrent)));
        if (targets.Count > 1 && !await Forms.Confirm(host, Tr("branches.menu.checkout"), name + "\n" + string.Join("\n", targets.Select(r => r.Name)))) return;
        await Run(Tr("ops.progress.checkout", name), async () =>
        {
            foreach (var r in targets)
            {
                CheckoutOutcome Go(CheckoutMode mode) => kind switch
                {
                    BranchKind.Local => r.Repo.CheckoutBranch(name, mode),
                    BranchKind.Remote => r.Repo.CheckoutRemoteBranch(name, mode),
                    _ => r.Repo.CheckoutRevision(name, mode),
                };
                CheckoutOutcome outcome;
                try { outcome = await Task.Run(() => Go(CheckoutMode.Normal)); }
                catch (CoreException.LocalChangesWouldBeOverwritten e)
                {
                    var force = Check(Tr("ops.checkoutProblem.force"));
                    if (!await Forms.Show(host, Tr("ops.checkoutProblem.title"), Stack(8, Wrap(r.Name),
                        Wrap(Tr("ops.checkoutProblem.message", string.Join("\n", e.files.Take(30)))), force),
                        T("继续", "Continue"))) return;
                    var mode = force.IsChecked == true ? CheckoutMode.Force : CheckoutMode.Smart;
                    if (mode == CheckoutMode.Force && !await Forms.Confirm(host, Tr("ops.checkoutProblem.force"),
                        T("将丢弃冲突的本地修改。", "Conflicting local changes will be discarded."))) return;
                    outcome = await Task.Run(() => Go(mode));
                }
                Notice(Tr(outcome.StashConflicts ? "ops.checkout.stashConflicts" : "ops.checkout.done", name), outcome.StashConflicts);
            }
        });
    }

    async Task DeleteBranch(Root root, BranchRef branch)
    {
        var name = branch.Name;
        bool remote = branch.Kind == BranchKind.Remote;
        var title = remote ? Tr("ops.deleteRemote.title", name) : Tr("branches.menu.delete");
        if (!await Forms.Confirm(host, title, root.Name + "   /   " + name)) return;
        await Run(title, async () =>
        {
            if (remote) await Task.Run(() => root.Repo.DeleteRemoteBranch(name));
            else
            {
                try { await Task.Run(() => root.Repo.DeleteBranch(name, false)); }
                catch (CoreException.BranchNotFullyMerged)
                {
                    if (await Forms.Confirm(host, Tr("ops.delete.notMerged.title"), Tr("ops.delete.notMerged.message", name), Tr("ops.delete.force")))
                        await Task.Run(() => root.Repo.DeleteBranch(name, true));
                }
            }
        });
    }
    async Task NewTag(Root root, string? hash = null)
    {
        var name = Input(Tr("tag.new.name"));
        var annotation = Input(T("留空创建轻量标签", "Leave blank for a lightweight tag"), multi: true);
        var revision = Input("HEAD", hash);
        if (!await Forms.Show(host, Tr("tag.new.title"), Stack(10, Forms.Field(Tr("tag.new.name"), name),
            Forms.Field(T("目标", "Target"), revision), Forms.Field(Tr("tag.new.message"), annotation)),
            Tr("tag.new.confirm"), focus: name)) return;
        if (Empty(name.Text) is not string tag || !await Task.Run(() => root.Repo.IsValidTagName(tag)))
            throw new InvalidOperationException(T("标签名称无效", "Invalid tag name"));
        string? target = Empty(revision.Text), note = Empty(annotation.Text);
        await Change(root, Tr("tag.new.confirm"), r => r.CreateTag(tag, target, note));
    }
    async Task RemoteTag(Root root, string tag, bool delete)
    {
        var title = delete ? T("删除远程标签", "Delete remote tag") : T("推送标签", "Push tag");
        if (await Forms.Pick(host, title, await Task.Run(root.Repo.Remotes), x => x.Name + "   " + x.Url) is not { } remote) return;
        if (await Forms.Confirm(host, title, $"{root.Name}   /   {remote.Name}   /   {tag}"))
            await Change(root, title, repo =>
            {
                if (delete) repo.DeleteRemoteTag(remote.Name, tag);
                else repo.PushTag(remote.Name, tag);
            });
    }
    async Task Compare(Root root, string branch)
    {
        LogCommit[] Page(string a, string b) => root.Repo.Log(new([a, "^" + b], [], null, null, [], null, LogOrder.Topological, 500)).Commits;
        var (incoming, outgoing) = await Task.Run(() => (Page(branch, "HEAD"), Page("HEAD", branch)));
        var win = Forms.Dialog(Tr("compare.title", branch, root.Branch), 810, 570);
        Control Side(string title, LogCommit[] commits)
        {
            var list = List<LogCommit>(c => Columns("92,*,145", Pad(Label(ShortId(c.Hash), Jade, 12), 6, 5), Label(c.Subject), Label(c.AuthorName, Dim, 12)));
            list.ItemsSource = commits;
            UI.Activate<LogCommit>(list, c => { win.Close(); return JumpTo(root, c.Hash); });
            return Rows("35,*", Label(title, Ink, 13, true), list);
        }
        win.Content = Pad(Rows("*,Auto,*", Side(Tr("compare.incoming", branch, root.Branch, incoming.Length), incoming),
            Divider(false), Side(Tr("compare.outgoing", root.Branch, branch, outgoing.Length), outgoing)));
        await win.ShowDialog(host);
    }
    async Task CompareWorking(Root root, string revision)
    {
        var files = await Task.Run(() => root.Repo.DiffWithWorkingTree(revision));
        var win = Forms.Dialog(Tr("compare.workingTree.title", revision), 640, 560);
        var list = ChangeList(root, files, file => { win.Close(); return WorkingDiff(root, revision, file); });
        win.Content = Pad(Rows("36,*", Label(Tr("compare.workingTree.message", files.Length)), list));
        await win.ShowDialog(host);
    }

    async Task Integrate(Root root, string title, Func<Repository, MergeOutcome> op, bool confirm = true)
    {
        if (confirm && !await Forms.Confirm(host, title, root.Name + "   ·   " + root.Branch + "\n" + title, T("继续", "Continue"))) return;
        MergeOutcome? outcome = null;
        await Run(title, async () =>
        {
            outcome = await Task.Run(() => op(root.Repo));
            Notice(title + "   ·   " + outcome, outcome == MergeOutcome.Conflicts);
        });
        if (outcome == MergeOutcome.Conflicts) await Conflicts(root);
    }
    async Task Continue(Root root)
    {
        if (root.State.Changes.Any(c => c.Conflict != null)) { await Conflicts(root); return; }
        if (root.State.State == RepositoryState.Merging)
        {
            SelectRoot(root);
            Left("commit", true);
            await PrefillMerge();
            message.Focus();
            return;
        }
        await Integrate(root, T("继续", "Continue"), repo => root.State.State switch
        {
            RepositoryState.Rebasing => repo.ContinueRebase(),
            RepositoryState.CherryPicking => repo.ContinueCherryPick(),
            RepositoryState.Reverting => repo.ContinueRevert(),
            _ => MergeOutcome.UpToDate,
        }, false);
    }
    async Task Abort(Root root)
    {
        var title = T("中止", "Abort") + " " + root.State.State;
        if (!await Forms.Confirm(host, title, root.Name + "\n" + T("本次操作中的冲突解决结果将丢失。", "This discards resolutions made during the operation."))) return;
        await Change(root, title, r =>
        {
            switch (root.State.State)
            {
                case RepositoryState.Rebasing: r.AbortRebase(); break;
                case RepositoryState.CherryPicking: r.AbortCherryPick(); break;
                case RepositoryState.Reverting: r.AbortRevert(); break;
                case RepositoryState.Merging: r.AbortMerge(); break;
            }
        });
    }
}
