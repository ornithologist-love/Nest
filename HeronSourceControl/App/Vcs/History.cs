namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    async Task<bool> CheckHistory(Root root, string[] hashes)
    {
        var repo = root.Repo;
        if (await Task.Run(() => hashes.Any(h => !repo.IsAncestor(h, "HEAD"))))
            throw new InvalidOperationException(T("请选择当前分支历史中的提交。", "Select commits reachable from HEAD."));
        return !await Task.Run(() => hashes.Any(repo.IsPushed)) || await Forms.Confirm(host,
            Tr("pushedWarning.title"), Tr("pushedWarning.message"), Tr("pushedWarning.confirm"));
    }
    async Task Replay(Root root, string[] hashes, bool revert)
    {
        var title = Tr(revert ? "ops.revert.name" : "ops.cherryPick.name");
        if (await Forms.Confirm(host, title, $"{root.Name} / {root.Branch}\n" + string.Join("\n", hashes.Select(ShortId))))
            await Integrate(root, title, r => revert ? r.RevertCommits(hashes) : r.CherryPick(hashes), false);
    }
    async Task Reset(Root root, LogCommit commit)
    {
        var modes = Enum.GetValues<ResetMode>();
        var select = Combo(modes, 1, m => Tr("reset." + m.ToString().ToLowerInvariant()));
        var help = Wrap(Tr("reset.mixed.help"), Dim);
        select.SelectionChanged += (_, _) =>
        {
            help.Text = Tr("reset." + modes[select.SelectedIndex].ToString().ToLowerInvariant() + ".help");
            help.Foreground = select.SelectedItem is ResetMode.Hard ? Red : Dim;
        };
        if (!await Forms.Show(host, Tr("reset.title"), Stack(12, Label($"{root.Name}   /   {root.Branch}"),
            Wrap(ShortId(commit.Hash) + "   " + commit.Subject), select, help), Tr("reset.confirm"))) return;
        var mode = (ResetMode)select.SelectedItem!;
        if (mode == ResetMode.Hard && !await Forms.Confirm(host, "git reset --hard",
            T("未提交的已跟踪文件修改将丢失。", "Uncommitted changes in tracked files will be lost."), Tr("reset.confirm"))) return;
        await Change(root, Tr("reset.confirm"), r => r.ResetTo(commit.Hash, mode));
    }
    async Task Undo(Root root, LogCommit commit)
    {
        if (!await CheckHistory(root, [commit.Hash]) || !await Forms.Confirm(host, Tr("log.menu.undoCommit"), commit.Subject)) return;
        await Change(root, Tr("log.menu.undoCommit"), r =>
        {
            if (r.Status().Branch.Oid != commit.Hash) throw new InvalidOperationException(T("HEAD 已改变，请刷新。", "HEAD changed. Refresh first."));
            r.UndoLastCommit();
        });
    }
    async Task EditMessage(Root root, LogCommit commit)
    {
        var details = await Task.Run(() => root.Repo.CommitDetails(commit.Hash));
        var text = await Forms.Ask(host, Tr("editMessage.title", ShortId(commit.Hash)), ShortId(commit.Hash), details.Message, true, Tr("editMessage.confirm"));
        if (text == null || text == details.Message || !await CheckHistory(root, [commit.Hash])) return;
        await Integrate(root, Tr("editMessage.name"), r => r.EditCommitMessage(commit.Hash, text), false);
    }
    async Task DropCommits(Root root, string[] hashes)
    {
        if (!await Forms.Confirm(host, Tr("drop.title", hashes.Length), Tr("drop.message") + "\n" +
            string.Join("\n", hashes.Select(ShortId)), Tr("drop.confirm")) || !await CheckHistory(root, hashes)) return;
        await Integrate(root, Tr("drop.name"), r => r.DropCommits(hashes), false);
    }

    sealed class RebaseItem(RebaseCommit commit)
    {
        public readonly RebaseCommit Commit = commit;
        public RebaseAction Action = RebaseAction.Pick;
        public string? Message;
        public TextBlock? ActionLabel;
        public void ShowAction()
        {
            if (ActionLabel == null) return;
            ActionLabel.Text = Tr("rebase.action." + Action.ToString().ToLowerInvariant());
            ActionLabel.Foreground = Action == RebaseAction.Drop ? Red : Action == RebaseAction.Pick ? Green : Yellow;
        }
    }
    async Task InteractiveRebase(Root root, string hash)
    {
        if (!await CheckHistory(root, [hash])) return;
        var head = root.State.Branch.Oid;
        var items = (await Task.Run(() => root.Repo.RebaseCommits(hash))).Select(c => new RebaseItem(c)).Reverse().ToList();
        var list = List<RebaseItem>(item =>
        {
            item.ActionLabel = Label("", Green, 12, true);
            item.ShowAction();
            var row = Columns("100,86,*,148", item.ActionLabel, Label(ShortId(item.Commit.Hash), Jade, 12),
                Label(item.Commit.Subject), Label(item.Commit.AuthorName, Dim, 12));
            row.Height = 28;
            return row;
        }, true);
        list.ItemsSource = items;
        var edit = Input(null, null, true);
        edit.Height = 106;
        var hint = Wrap(Tr("rebase.hint"), Dim);
        RebaseItem? current = null;
        void Select()
        {
            current = list.SelectedItems?.Count == 1 ? list.SelectedItem as RebaseItem : null;
            edit.IsEnabled = current?.Action is RebaseAction.Reword or RebaseAction.Squash;
            edit.Text = current?.Message ?? current?.Commit.Message ?? "";
            hint.Text = edit.IsEnabled ? Tr("rebase.message.title", ShortId(current!.Commit.Hash)) : Tr("rebase.hint");
        }
        list.SelectionChanged += (_, _) => Select();
        edit.TextChanged += (_, _) => { if (current != null && edit.IsEnabled) current.Message = edit.Text; };
        list.SelectedIndex = 0;
        void Set(RebaseAction action)
        {
            foreach (var item in list.SelectedItems!.OfType<RebaseItem>())
            {
                item.Action = action;
                item.ShowAction();
                item.Message = action == RebaseAction.Reword ? item.Commit.Message : null;
                if (action == RebaseAction.Squash)
                {
                    var target = items.Skip(items.IndexOf(item) + 1).FirstOrDefault(r => r.Action is RebaseAction.Pick or RebaseAction.Reword or RebaseAction.Edit);
                    if (target != null) item.Message = (target.Message ?? target.Commit.Message) + "\n\n" + item.Commit.Message;
                }
            }
            Select();
            if (edit.IsEnabled) edit.Focus();
        }
        void Move(int delta)
        {
            int from = list.SelectedIndex, to = from + delta;
            if (from < 0 || to < 0 || to >= items.Count) return;
            (items[from], items[to]) = (items[to], items[from]);
            list.ItemsSource = items.ToArray();
            list.SelectedIndex = to;
            list.ScrollIntoView(to);
        }
        var bar = Line(5, Tool(IconId.ArrowUp, Tr("rebase.moveUp"), () => Move(-1)),
            Tool(IconId.ArrowDown, Tr("rebase.moveDown"), () => Move(1)));
        foreach (var action in Enum.GetValues<RebaseAction>())
            bar.Children.Add(Btn(Tr("rebase.action." + action.ToString().ToLowerInvariant()), () => Set(action)));
        string? Validate()
        {
            var first = items.LastOrDefault(i => i.Action != RebaseAction.Drop);
            if (first == null) return Tr("rebase.invalid.allDropped");
            if (first.Action is RebaseAction.Fixup or RebaseAction.Squash) return Tr("rebase.invalid.firstSquash");
            if (items.Any(i => i.Action == RebaseAction.Reword && Empty(i.Message) == null))
                return T("请填写新的提交信息。", "Enter a commit message.");
            return null;
        }
        if (!await Forms.Show(host, Tr("rebase.title", items.Count, root.Branch),
            Rows("40,*,38,110", bar, list, hint, edit), Tr("rebase.start"), 840, 630, Validate)) return;
        var steps = items.AsEnumerable().Reverse().Select(i => new RebaseStep(i.Commit.Hash, i.Action, i.Message)).ToArray();
        await Integrate(root, Tr("ops.rebase.name"), repo =>
        {
            if (repo.Status().Branch.Oid != head) throw new InvalidOperationException(T("HEAD 已改变，请刷新。", "HEAD changed. Refresh first."));
            return repo.InteractiveRebase(hash, steps);
        }, false);
    }
}
