namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    public Task FetchCurrent() => Fetch([Target]);
    public Task UpdateCurrent() => Update([Target]);
    public Task PushCurrent() => PushRoots([Target]);
    public Task FetchAll() => Fetch(Roots.ToArray());
    Task Fetch(Root[] roots) => Run(Tr("ops.progress.fetch"), async () =>
    {
        var counts = await Task.WhenAll(roots.Select(root => Task.Run(() => root.Repo.Fetch(true))));
        Notice(Tr("ops.fetch.done", counts.Sum(x => (long)x)));
    });

    public Task UpdateAll() => Update(Roots.ToArray());
    async Task Update(Root[] roots)
    {
        var method = GitSettings.UpdateMethod;
        if (GitSettings.ShowUpdateDialog)
        {
            var select = Combo(new[] { UpdateMethod.Merge, UpdateMethod.Rebase }, method == UpdateMethod.Rebase ? 1 : 0,
                item => Tr(item == UpdateMethod.Merge ? "ops.update.merge.title" : "ops.update.rebase.title"));
            var help = Wrap("", Dim);
            void Explain() => help.Text = Tr(select.SelectedIndex == 0 ? "ops.update.merge" : "ops.update.rebase");
            Explain();
            select.SelectionChanged += (_, _) => Explain();
            var skip = Check(Tr("ops.update.dontShow"));
            if (!await Forms.Show(host, Tr("ops.update.title"), Stack(10, Wrap(Tr("ops.update.message")),
                Wrap(string.Join("  ·  ", roots.Select(r => r.Name + "/" + r.Branch)), Jade), select, help, skip),
                Tr("ops.update.confirm"))) return;
            method = GitSettings.UpdateMethod = (UpdateMethod)select.SelectedItem!;
            GitSettings.ShowUpdateDialog = skip.IsChecked != true;
        }
        var conflicts = new List<Root>();
        var messages = new List<string>();
        await Run(Tr("ops.progress.update"), async () =>
        {
            foreach (var root in roots)
            {
                try
                {
                    var result = await Task.Run(() => root.Repo.UpdateProject(method));
                    if (result.Outcome == MergeOutcome.Conflicts || result.StashConflicts) conflicts.Add(root);
                    messages.Add(root.Name + "  " + (result.Outcome == MergeOutcome.UpToDate ? Tr("ops.update.upToDate") :
                        Tr(result.StashConflicts ? "ops.update.stashConflicts" : "ops.update.done", result.Received)) +
                        (result.StashKept ? "   " + Tr("ops.conflicts.stashKept") : ""));
                }
                catch (CoreException e) when (roots.Length > 1) { messages.Add(root.Name + "  " + L10n.Message(e)); }
            }
            Notice(string.Join("   ·   ", messages), conflicts.Count > 0);
        });
        foreach (var root in conflicts) await Conflicts(root);
    }

    public Task PushAll() => PushRoots(Roots.ToArray());
    async Task PushRoots(IReadOnlyList<Root> roots)
    {
        if (roots.Count == 1) { await Push(roots[0]); return; }
        var targets = new Dictionary<Root, (CheckBox Box, PushTarget Target)>();
        var body = Stack(10, Wrap(Tr("workspace.push.message")));
        foreach (var root in roots)
        {
            try
            {
                var t = await Task.Run(root.Repo.PushTarget);
                if (t.Remote == null || t.Commits.Length == 0) { body.Children.Add(Label(root.Name + "    " + Tr(t.Remote == null ? "push.noRemote" : "push.noCommits"), Dim)); continue; }
                var box = Check(Tr("workspace.push.item", root.Name, t.LocalBranch, $"{t.Remote}/{t.RemoteBranch}", t.Commits.Length), true);
                body.Children.Add(box);
                targets.Add(root, (box, t));
            }
            catch (CoreException ex) { body.Children.Add(Wrap(root.Name + "   " + L10n.Message(ex), Yellow)); }
        }
        if (targets.Count == 0) { await Forms.Show(host, Tr("workspace.push.nothing"), body, cancel: false); return; }
        if (!await Forms.Show(host, Tr("workspace.push.title"), body, Tr("workspace.push.confirm"), 610)) return;
        foreach (var (root, (box, t)) in targets)
            if (box.IsChecked == true) await PerformPush(root, new(t.LocalBranch, t.Remote!, t.RemoteBranch, false, false, !t.HasUpstream));
    }
    async Task Push(Root root, string? branch = null)
    {
        var (target, remotes) = await Task.Run(() =>
            (branch == null ? root.Repo.PushTarget() : root.Repo.PushTargetFor(branch), root.Repo.Remotes()));
        if (remotes.Length == 0) { await Forms.Alert(host, Tr("git.action.push"), Tr("push.noRemote")); await Remotes(root); return; }
        var remote = Combo(remotes, Math.Max(0, Array.FindIndex(remotes, r => r.Name == target.Remote)), r => r.Name);
        var dest = Input(null, target.RemoteBranch);
        var tags = Check(Tr("push.tags"));
        var upstream = Check(Tr("push.setUpstream"), !target.HasUpstream);
        var force = Check(Tr("push.force") + "  (--force-with-lease)");
        var commits = List<OutgoingCommit>(c => Columns("86,*,145", Pad(Label(ShortId(c.Hash), Jade, 12), 6, 5),
            Label(c.Subject), Label(c.AuthorName, Dim, 12)));
        commits.ItemsSource = target.Commits;
        var count = Label(Tr("push.commits", target.Commits.Length), Dim, 12);
        void Destination()
        {
            bool same = dest.Text == target.RemoteBranch && (remote.SelectedItem as Remote)?.Name == target.Remote;
            commits.IsVisible = same;
            count.Text = same ? Tr("push.commits", target.Commits.Length) :
                T("已更改推送目标，原目标的提交列表已隐藏。", "Destination changed. Original outgoing list hidden.");
        }
        dest.TextChanged += (_, _) => Destination();
        remote.SelectionChanged += (_, _) => Destination();
        var body = Rows("42,32,*,40,Auto", Columns("*,150,*,Auto", Label(target.LocalBranch + "    →", Ink, 14, true), remote, dest, new Border()),
            count, commits, Line(16, tags, upstream), force);
        if (!await Forms.Show(host, Tr("push.title", root.Name), body, Tr("push.push"), 700, 510,
            validate: () => Empty(dest.Text) == null ? Tr("ops.validate.invalid") : null)) return;
        var to = dest.Text!.Trim();
        if (!await Task.Run(() => root.Repo.IsValidBranchName(to))) throw new InvalidOperationException(Tr("ops.validate.invalid"));
        var name = ((Remote)remote.SelectedItem!).Name;
        if (force.IsChecked == true && !await Forms.Confirm(host, Tr("push.force.confirm.title"),
            Tr("push.force.confirm.message", name + "/" + to), Tr("push.force"))) return;
        await PerformPush(root, new(target.LocalBranch, name, to, force.IsChecked == true, tags.IsChecked == true, upstream.IsChecked == true));
    }
    async Task PerformPush(Root root, PushOptions options)
    {
        var destination = options.Remote + "/" + options.RemoteBranch;
        try
        {
            await Run(Tr("ops.progress.push", destination), async () =>
            {
                var result = await Task.Run(() => root.Repo.Push(options));
                Notice(result.UpToDate ? Tr("ops.push.upToDate") : Tr("ops.push.done", result.PushedCommits, destination));
            });
        }
        catch (CoreException.PushRejected e)
        {
            if (await Forms.Confirm(host, Tr("ops.pushRejected.title"), Tr("ops.error.pushRejected", e.reason),
                    Tr("ops.pushRejected.update"))) await Update([root]);
        }
    }

    async Task Remotes(Root root)
    {
        var win = Forms.Dialog(Tr("remotes.title") + "   ·   " + root.Name, 640, 400);
        var list = List<Remote>(r => Pad(Columns("125,*", Label(r.Name, Jade), Label(r.Url)), 8, 7));
        async Task LoadRemotes()
        {
            list.ItemsSource = await Task.Run(root.Repo.Remotes);
            list.SelectedIndex = 0;
        }
        async Task Edit(Remote? existing)
        {
            var name = Input("origin", existing?.Name ?? "origin");
            var url = Input("URL", existing?.Url);
            string title = Tr(existing == null ? "remotes.add.title" : "remotes.edit.title");
            if (!await Forms.Show(win, title, Stack(10, Forms.Field(Tr("remotes.name"), name), Forms.Field(Tr("remotes.url"), url)),
                Tr("remotes.save"), 545, focus: url, validate: () => Empty(name.Text) == null || Empty(url.Text) == null ?
                    T("请输入名称和地址", "Name and URL required") : null)) return;
            string newName = name.Text!.Trim(), address = url.Text!.Trim();
            await Change(root, title, repo =>
            {
                if (existing == null) repo.AddRemote(newName, address);
                else
                {
                    if (newName != existing.Name) repo.RenameRemote(existing.Name, newName);
                    if (address != existing.Url) repo.SetRemoteUrl(newName, address);
                }
            });
            await LoadRemotes();
        }
        async Task Remove()
        {
            if (list.SelectedItem is not Remote r ||
                !await Forms.Confirm(win, Tr("remotes.remove.title", r.Name), r.Url, Tr("remotes.remove"))) return;
            await Change(root, Tr("remotes.remove"), repo => repo.RemoveRemote(r.Name));
            await LoadRemotes();
        }
        UI.Activate<Remote>(list, Edit);
        var tools = Line(6, Btn(Tr("remotes.add"), () => Edit(null)),
            Btn(Tr("remotes.edit"), () => list.SelectedItem is Remote r ? Edit(r) : Task.CompletedTask),
            Btn(Tr("remotes.remove"), Remove));
        win.Content = Pad(Rows("40,*", tools, list), 12, 8);
        await LoadRemotes();
        await win.ShowDialog(host);
    }
}
