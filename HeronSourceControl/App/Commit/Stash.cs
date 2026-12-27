namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    bool shelfMode;
    void OpenStash(bool shelf)
    {
        shelfMode = shelf;
        Left("stash", true);
    }
    async Task Stash(Entry[]? files = null)
    {
        files ??= [];
        var plans = files.GroupBy(f => f.Root).ToDictionary(g => g.Key, g => g.Select(f => f.Path).ToArray());
        if (plans.Count == 0) plans.Add(Target, []);
        var note = Input(Tr("stash.dialog.placeholder"));
        var keep = Check(Tr("stash.dialog.keepIndex"));
        var untracked = Check(Tr("stash.dialog.untracked"), files.Any(e => e.Change.IsUntracked()));
        if (!await Forms.Show(host, files.Length == 0 ? Tr("stash.dialog.title") : Tr("stash.dialog.titleSelected", files.Length),
            Stack(10, Wrap(Tr("stash.dialog.message", string.Join(", ", plans.Keys.Select(r => r.Name + "/" + r.Branch)))),
                note, keep, untracked), Tr("stash.dialog.confirm"), focus: note)) return;
        await Run(Tr("ops.progress.stash"), async () =>
        {
            foreach (var (root, paths) in plans)
            {
                var options = new StashOptions(Empty(note.Text), paths, untracked.IsChecked == true, keep.IsChecked == true);
                var result = await Task.Run(() => root.Repo.StashChanges(options));
                Notice(Tr(result ? "stash.done" : "stash.nothing"));
            }
        });
    }

    async Task Shelve(Entry[] files)
    {
        if (files.Length == 0) files = Included.Length == 0 ? entries : Included;
        var choices = files.Where(f => f.Change.Conflict == null).ToDictionary(f => f, f => Check(f.Root.Name + "/" + f.Path, true));
        if (choices.Count == 0) { Notice(Tr("commit.partial.nothing")); return; }
        var name = Input(Tr("shelf.dialog.message"), Empty(message.Text)?.Split('\n')[0] ?? Tr("shelf.defaultName"));
        if (!await Forms.Show(host, Tr("shelf.dialog.titleSelected", choices.Count),
            Stack(8, name, Wrap(T("搁置后，选中的修改将从工作区移除。", "Shelving removes the checked changes from the working tree."), Yellow),
                Stack(3, [.. choices.Values])), Tr("shelf.dialog.confirm"), 580, focus: name)) return;
        string text = name.Text ?? "";
        await Run(Tr("ops.progress.shelve"), async () =>
        {
            foreach (var group in choices.Where(p => p.Value.IsChecked == true).Select(p => p.Key).GroupBy(f => f.Root))
            {
                var result = await Task.Run(() => group.Key.Repo.ShelveChanges(group.Select(f => f.Path).ToArray(), text));
                Notice(Tr("shelf.done", result.Name, result.Files.Length));
            }
        });
    }
    Control StashPanel()
    {
        var shelf = Flat(T("搁置", "Shelf"), () => OpenStash(true));
        var stash = Flat(T("贮藏", "Stash"), () => OpenStash(false));
        (shelfMode ? shelf : stash).Background = Hover;
        var add = Tool(IconId.Plus, Tr(shelfMode ? "shelf.menu.shelve" : "stash.menu.stash"),
            () => shelfMode ? Shelve([]) : Stash());
        var tools = Columns("*,Auto", Line(3, Flat(Tr("toolwindow.commit"), () => Left("commit", true)), shelf, stash),
            Line(1, add, Tool(IconId.Refresh, Tr("git.action.refresh"), () => Refresh())));
        return Rows("Auto,*", Bar(tools), shelfMode ? Shelves(Target) : Stashes(Target));
    }
    Control Stashes(Root root)
    {
        var list = List<StashEntry>(s => Pad(Stack(3, Label(s.Message, Ink, 13, true),
            Label($"stash@{{{s.Index}}}   {s.Branch}   {LogDates.Short(s.Time)}", Dim, 11)), 6, 6));
        var files = new Border();
        void Verify(StashEntry s)
        {
            if (!root.Repo.Stashes().Any(v => v.Index == s.Index && v.Hash == s.Hash))
                throw new InvalidOperationException(T("贮藏已改变，请刷新。", "Stash list changed. Refresh first."));
        }
        async Task Apply(StashEntry s, bool pop, bool index)
        {
            if (pop && !await Forms.Confirm(host, Tr("stash.action.pop"), s.Message)) return;
            await Change(root, Tr("stash.unstash.name"), r =>
            {
                Verify(s);
                r.ApplyStash(s.Index, pop, index);
            });
            if (root.State.Changes.Any(x => x.Conflict != null)) await Conflicts(root);
        }
        IEnumerable<Control> Menu(StashEntry s)
        {
            yield return Item(Tr("stash.action.apply"), () => Apply(s, false, false));
            yield return Item(Tr("stash.action.applyIndex"), () => Apply(s, false, true));
            yield return Item(Tr("stash.action.pop"), () => Apply(s, true, false));
            yield return Item(Tr("stash.action.branch"), async () =>
            {
                if (await Forms.Ask(host, Tr("stash.branch.title"), s.Message) is string name)
                    await Change(root, Tr("stash.action.branch"), r => { Verify(s); r.StashToBranch(s.Index, name); });
            });
            yield return new Separator();
            yield return Item(Tr("stash.action.drop"), async () =>
            {
                if (await Forms.Confirm(host, Tr("stash.drop.title"), Tr("stash.drop.message", s.Message), Tr("stash.drop.confirm")))
                    await Change(root, Tr("stash.action.drop"), r => { Verify(s); r.DropStash(s.Index); });
            });
            yield return Item(Tr("stash.action.clear"), async () =>
            {
                if (await Forms.Confirm(host, Tr("stash.clear.title"), Tr("stash.clear.message", root.Stashes.Length), Tr("stash.clear.confirm")))
                    await Change(root, Tr("stash.action.clear"), r => r.ClearStashes());
            });
        }
        MenuFor(list, () => list.SelectedItem is StashEntry s ? Menu(s) : []);
        list.SelectionChanged += async (_, _) => await Guard(async () =>
        {
            files.Child = null;
            if (list.SelectedItem is not StashEntry s) return;
            var paths = await Task.Run(() => { Verify(s); return root.Repo.StashFiles(s.Index); });
            if (!Equals(list.SelectedItem, s)) return;
            files.Child = ChangeList(root, paths, f =>
            {
                var refs = CoreApi.StashRevisions(s.Index, f.Kind == ChangeKind.Untracked);
                return CommitDiff(root, refs.Changed, refs.Base, f);
            });
        }, host);
        list.ItemsSource = root.Stashes;
        list.SelectedIndex = 0;
        var bar = Line(8, Btn(Tr("stash.action.apply"), () => list.SelectedItem is StashEntry s ? Apply(s, false, false) : Task.CompletedTask),
            Btn(Tr("stash.action.pop"), () => list.SelectedItem is StashEntry s ? Apply(s, true, false) : Task.CompletedTask));
        return root.Stashes.Length == 0 ? Pad(Wrap(Tr("stash.empty"), Dim), 12, 12) :
            Rows("*,Auto,*,Auto", list, Divider(false, 2), files, Pad(bar));
    }

    Control Shelves(Root root)
    {
        var list = List<ShelfEntry>(s => Pad(Stack(4, Label(s.Name, Ink, 13, true),
            Label(LogDates.Short(s.Time) + "   ·   " + Tr("commit.group.files", s.Files.Length), Dim, 11)), 6, 6));
        var files = List<PatchFile>(f => FileRow(f.Path, Jade, $"+{f.Added} −{f.Deleted}"), true);
        var empty = Wrap(Tr("shelf.empty"), Dim);
        empty.IsVisible = false;
        async Task Restore(bool keep)
        {
            if (list.SelectedItem is not ShelfEntry shelf) return;
            var paths = files.SelectedItems!.OfType<PatchFile>().Select(f => f.Path).ToArray();
            if (!await Forms.Confirm(host, Tr(keep ? "shelf.action.unshelveKeep" : "shelf.action.unshelve"),
                shelf.Name + "\n" + (paths.Length == 0 ? Tr("commit.group.files", shelf.Files.Length) : string.Join("\n", paths)))) return;
            await Change(root, Tr("shelf.unshelve.name"), r => r.Unshelve(shelf.Id, paths, keep));
            if (root.State.Changes.Any(x => x.Conflict != null)) await Conflicts(root);
        }
        IEnumerable<Control> Menu(ShelfEntry s)
        {
            yield return Item(Tr("shelf.action.unshelve"), () => Restore(false));
            yield return Item(Tr("shelf.action.unshelveKeep"), () => Restore(true));
            yield return Item(Tr("shelf.action.rename"), async () =>
            {
                if (await Forms.Ask(host, Tr("shelf.rename.title"), Tr("shelf.dialog.message"), s.Name) is string name)
                    await Change(root, Tr("shelf.action.rename"), r => r.RenameShelf(s.Id, name));
            });
            yield return Item(Tr("commit.action.showDiff"), async () =>
                ShowText(root, s.Name + ".patch", await Task.Run(() => root.Repo.ShelfPatch(s.Id))));
            yield return Item(Tr("shelf.action.delete"), async () =>
            {
                if (await Forms.Confirm(host, Tr("shelf.delete.title"), Tr("shelf.delete.message", s.Name), Tr("shelf.delete.confirm")))
                    await Change(root, Tr("shelf.action.delete"), r => r.DeleteShelf(s.Id));
            });
        }
        MenuFor(list, () => list.SelectedItem is ShelfEntry s ? Menu(s) : []);
        MenuFor(files, () => list.SelectedItem is ShelfEntry s ? Menu(s) : []);
        list.SelectionChanged += (_, _) => files.ItemsSource = (list.SelectedItem as ShelfEntry)?.Files;
        UI.Activate<PatchFile>(files, async file =>
        {
            if (list.SelectedItem is not ShelfEntry s) return;
            var v = await Task.Run(() => root.Repo.ShelfFileVersions(s.Id, file.Path));
            await OpenDiff(root, file.Path, "shelf:" + s.Id, Tr("diff.title.shelfBase"), s.Name, v.Base ?? "", v.Text ?? "");
        });
        _ = Guard(async () =>
        {
            var shelves = await Task.Run(root.Repo.Shelves);
            list.ItemsSource = shelves;
            list.SelectedIndex = 0;
            empty.IsVisible = shelves.Length == 0;
        }, host);
        return Rows("Auto,*,Auto,*,Auto", empty, list, Divider(false, 2), files, Pad(Line(5,
            Btn(Tr("shelf.action.unshelve"), () => Restore(false)),
            Btn(Tr("shelf.action.unshelveKeep"), () => Restore(true)))));
    }
}
