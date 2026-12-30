namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    async Task Submodules()
    {
        var root = Target;
        var modules = await Task.Run(root.Repo.Submodules);
        if (modules.Length == 0) { await Forms.Alert(host, Tr("submodules.title"), Tr("submodules.empty")); return; }
        var boxes = new Dictionary<Submodule, CheckBox>();
        var items = Stack(10);
        foreach (var module in modules)
        {
            var box = Check(module.Path, true);
            boxes.Add(module, box);
            var more = Btn(Tr("submodules.open"), async () =>
            {
                if (Active is { } win && win != host) win.Close(false);
                await host.Open(root.Resolve(module.Path));
            });
            more.IsEnabled = module.State != SubmoduleState.Uninitialized;
            items.Children.Add(Columns("*,Auto", Stack(3, box, Label($"{SubmoduleStateLabel(module.State)}   {ShortId(module.Head)}   {module.Url}", Dim, 12)), more));
        }
        var recursive = Check(Tr("worktree.recursive"), true);
        items.Children.Add(recursive);
        if (!await Forms.Show(host, Tr("submodules.title"), items, Tr("submodules.update"), 650)) return;
        var paths = boxes.Where(p => p.Value.IsChecked == true).Select(p => p.Key.Path).ToArray();
        var recurse = recursive.IsChecked == true;
        if (paths.Length > 0) await Change(root, Tr("submodules.update"), r => r.UpdateSubmodules(paths, recurse));
    }

    async Task NewWorktree()
    {
        var root = Target;
        var folder = Input(Tr("worktree.worktreeDirectory"));
        var branch = Input(Tr("worktree.existingOrNewBranchName"));
        var start = Input("HEAD");
        var heads = root.Branches.Where(b => b.Kind == BranchKind.Local).ToArray();
        var choose = Drop(Label(Tr("worktree.existingBranch")), Tr("git.action.branches"),
            () => heads.Select(b => Item(b.Name, () => { branch.Text = b.Name; })));
        string last = "";
        branch.TextChanged += (_, _) =>
        {
            var name = Empty(branch.Text);
            start.IsEnabled = !heads.Any(b => b.Name == name);
            if (name == null || folder.Text != last) return;
            last = root.Folder + "-" + name.Replace('/', '-').Replace('\\', '-');
            folder.Text = last;
        };
        var body = Stack(10, Wrap(Tr("worktree.new.message"), Dim),
            Forms.Field(Tr("worktree.new.branch"), Columns("*,Auto", branch, choose)),
            Forms.Field(Tr("worktree.new.location"), Forms.PathField(folder)),
            Forms.Field(Tr("worktree.startPoint"), start));
        if (!await Forms.Show(host, Tr("worktree.new.title"), body, Tr("worktree.new.confirm"), 580, focus: branch,
            validate: () => Empty(branch.Text) == null || Empty(folder.Text) == null || !Path.IsPathFullyQualified(folder.Text!)
                ? Tr("worktree.enterBranchNameAndAbsolute") : null)) return;
        var path = folder.Text!.Trim();
        var name = branch.Text!.Trim();
        var point = Empty(start.Text);
        var existing = heads.Any(b => b.Name == name);
        await Change(root, Tr("worktree.new"), r => r.AddWorktree(path, existing ? name : null, existing ? null : name, existing ? null : point));
        Bottom("worktrees", true);
    }
    async Task RemoveWorktree(Root root, Worktree tree)
    {
        if (tree.IsMain || tree.IsCurrent || tree.Locked || !await Forms.Confirm(host, Tr("worktree.remove.title"), tree.Path, Tr("worktree.remove"))) return;
        await Run(Tr("worktree.remove"), async () =>
        {
            try { await Task.Run(() => root.Repo.RemoveWorktree(tree.Path, false)); }
            catch (CoreException.CommandFailed ex) when (ex.stderr.Contains("modified or untracked", StringComparison.OrdinalIgnoreCase))
            {
                if (await Forms.Confirm(host, Tr("worktree.remove.dirty.title"), tree.Path + "\n" + Tr("worktree.remove.dirty.message"),
                    Tr("worktree.remove.force"))) await Task.Run(() => root.Repo.RemoveWorktree(tree.Path, true));
            }
        });
    }
    Control WorktreePanel()
    {
        var root = Target;
        var list = List<Worktree>(w =>
        {
            var title = w.Branch ?? Tr("worktree.detached");
            if (w.IsMain) title += "   ·   " + Tr("worktree.main");
            if (w.Locked) title += "   ·   " + Tr("worktree.locked");
            if (w.Prunable) title += "   ·   " + Tr("worktree.prunable");
            var remove = Tool(IconId.Trash, Tr("worktree.remove"), () => RemoveWorktree(root, w));
            remove.IsEnabled = !w.IsMain && !w.IsCurrent && !w.Locked;
            return Pad(Columns("230,95,*,Auto,Auto", Label(title, w.IsCurrent ? Green : Ink, 13, w.IsCurrent),
                Label(ShortId(w.Head), Jade), Label(w.Path, Dim), Btn(Tr("worktree.open"), () => host.Open(w.Path)), remove), 6, 4);
        });
        UI.Activate<Worktree>(list, tree => host.Open(tree.Path));
        async Task Reload() => list.ItemsSource = await Task.Run(root.Repo.Worktrees);
        _ = Guard(Reload, host);
        return Rows("36,*", Line(8, Btn(Tr("worktree.new"), NewWorktree), Btn(Tr("worktree.prune"), async () =>
        {
            if (await Forms.Confirm(host, "git worktree prune", root.Folder))
                await Change(root, Tr("worktree.prune"), r => r.PruneWorktrees());
        }), Tool(IconId.Refresh, Tr("git.action.refresh"), Reload)), list);
    }
    async Task ExportPatch(Root root, string[] files, string[]? commits = null)
    {
        var patch = await Task.Run(() => commits == null ? root.Repo.CreatePatch(files) : root.Repo.CreatePatchFromCommits(commits));
        if (patch.Length == 0) { Notice(Tr("patch.empty")); return; }
        var result = await host.StorageProvider.SaveFilePickerAsync(new()
        {
            SuggestedFileName = (commits?.Length == 1 ? ShortId(commits[0]) : root.Name) + ".patch",
            DefaultExtension = "patch", FileTypeChoices = [new(Tr("patch.fileType")) { Patterns = ["*.patch", "*.diff"] }],
        });
        if (result?.TryGetLocalPath() is not string path) return;
        await File.WriteAllTextAsync(path, patch, new System.Text.UTF8Encoding(false));
        Notice(Tr("patch.created", Path.GetFileName(path)));
    }

    public async Task ApplyPatch(string? path = null)
    {
        path ??= await Forms.OpenFile(host, Tr("patch.menu.apply"));
        if (path == null) return;
        var root = Target;
        var text = await File.ReadAllTextAsync(path);
        var (files, clean) = await Task.Run(() => (root.Repo.PatchFiles(text), root.Repo.CanApplyPatch(text)));
        var list = List<PatchFile>(f => FileRow(f.Path, Jade, $"+{f.Added}  −{f.Deleted}"));
        list.ItemsSource = files;
        var body = Rows("36,*,Auto", Label(root.Name + "    ·    " + Tr("patch.apply.files", files.Length)), list,
            Wrap(clean ? "" : Tr("patch.apply.threeWay"), Yellow));
        if (!await Forms.Show(host, Tr("patch.apply.title", Path.GetFileName(path)), body, Tr("patch.apply.confirm"), 620, 475)) return;
        await Change(root, Tr("patch.apply.name"), r => r.ApplyPatch(text, true));
        if (root.State.Changes.Any(c => c.Conflict != null)) await Conflicts(root);
        else Notice(Tr("patch.applied", Path.GetFileName(path)));
    }

    TextCanvas? console;
    bool showBackground;
    ulong lastCommand;
    Control ConsolePanel()
    {
        var view = console = new TextCanvas { FontSize = 12, Background = Base, Foreground = Ink };
        lastCommand = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => ReloadConsole();
        view.AttachedToVisualTree += (_, _) => { ReloadConsole(); timer.Start(); };
        view.DetachedFromVisualTree += (_, _) => timer.Stop();
        return Rows("35,*", Line(8, Tool(IconId.ClearAll, Tr("console.clear"), () =>
        {
            CoreApi.ClearConsole(); view.Text = ""; lastCommand = 0;
        }), Check(Tr("console.showBackground"), showBackground, yes =>
        {
            showBackground = yes; view.Text = ""; lastCommand = 0; ReloadConsole();
        })), view);
    }
    void ReloadConsole()
    {
        if (console == null || disposed) return;
        var logs = CoreApi.ConsoleEntries(lastCommand);
        if (logs.Length == 0) return;
        lastCommand = logs[^1].Id;
        var lines = logs.Where(e => (showBackground || !e.Background) && Roots.Any(r => RecentProjects.SamePath(r.Folder, e.Cwd)))
            .Select(e => $"{DateTimeOffset.FromUnixTimeMilliseconds(e.TimeMs).LocalDateTime:T}  [{Path.GetFileName(e.Cwd)}] {e.Command}   → {e.ExitCode}  ({e.DurationMs} ms)\n" +
                (e.Output.Length == 0 ? "" : e.Output.TrimEnd() + "\n"));
        var text = string.Concat(lines);
        if (text.Length == 0) return;
        console.AppendText(text);
        if (console.LineCount > 4500) console.Document.Remove(0, console.Document.GetLineByNumber(console.LineCount - 4000).Offset);
        console.ScrollToEnd();
    }
}
