namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    sealed record Entry(Root Root, FileChange Change)
    {
        public string Path => Change.Path;
        public string Key { get; } = Root.Key(Change.Path);
    }
    enum Side { Changelist, Index, Worktree }
    sealed record GroupRow(Root Root, string Id, string Title, Changelist? Group, Entry[] Files, bool Conflict, Side Side);
    sealed record CommitRow(GroupRow Parent, Entry? File, int Depth = 0, string? DirectoryPath = null);
    readonly HashSet<string> included = new(Paths), known = new(Paths);
    readonly FileTreeFilter<string> fileQuery = new();
    HashSet<string> collapsed => fileQuery.Folds;
    readonly LineSelectionStore partials = new();
    readonly TextBox message = Input(Tr("commit.message.placeholder"), multi: true);
    readonly CheckBox amend = Check(T("修改上次提交", "Amend last commit"));
    readonly TextBlock count = Label("", Dim, 11);
    readonly Border changeBody = new();
    readonly TextBox fileFilter = Input(T("筛选文件或路径", "Filter files or paths"));
    Button commitButton = null!, commitPush = null!, generate = null!;
    ListBox changes = null!;
    Grid commitPanel = null!;
    Entry[] entries = [];
    readonly List<GroupRow> groups = [];
    string? beforeAmend, prefill;
    bool signOff, hooks = true, committing;
    bool staging = MainWindow.StagingEnabled;
    int stagedCount;
    Grid commitBody = null!;
    Button newGroup = null!;
    Entry[] Included => entries.Where(f => f.Change.Conflict == null && (staging ? IsStaged(f) : included.Contains(f.Key))).ToArray();
    Entry[] Selected => changes.SelectedItems!.OfType<CommitRow>().SelectMany(x => x.File == null ? x.Parent.Files : [x.File])
        .DistinctBy(f => f.Key, Paths).ToArray();

    void BuildCommit()
    {
        changes = List<CommitRow>(CommitRowView, true);
        Tip(changes, Tr("commit.changes.accessibility"));
        MenuFor(changes, ChangeMenu);
        FileTree.Connect<CommitRow>(changes, row => row.Depth, row => row.File == null,
            row => collapsed.Contains(row.Parent.Id), OpenRow, DoubleClickChange);
        changes.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Space && !staging)
            {
                e.Handled = true;
                ToggleFiles(Selected);
            }
            if (e.Key == Key.F4 && changes.SelectedItem is CommitRow { File: { } f })
            {
                e.Handled = true;
                await Guard(() => f.Change.IsSubmodule ? OpenModule(f.Root, f.Path) : OpenFile(f.Root, f.Path), host);
            }
        };
        changes.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (!staging || changes.SelectedItem is not CommitRow row ||
                e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
            bool handle = e.Key switch
            {
                Key.Space => true,
                Key.Add or Key.OemPlus => row.Parent.Side == Side.Worktree,
                Key.Subtract or Key.OemMinus => row.Parent.Side == Side.Index,
                _ => false,
            };
            if (!handle) return;
            e.Handled = true;
            await Guard(() => StageSelected(row), host);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        fileFilter.IsVisible = false;
        // TextChanged is deferred. Replace the actionable rows as soon as the filter value changes.
        fileFilter.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) RenderChanges();
        };
        viewMode.Click += (_, _) =>
        {
            Settings.Set("git.tree", treeMode = !treeMode);
            fileQuery.ClearFolds();
            ChangeViewMode();
            RenderChanges();
        };
        ChangeViewMode();
        foldTree.Click += (_, _) => ToggleFolders();
        var more = Tool(IconId.More, T("更多操作", "More actions"), () => { });
        more.Click += (_, _) => Popup(more,
        [
            Item(Tr("git.action.refresh"), () => Refresh(), true, "F5"),
            Item(Tr("commit.action.showDiff"), FirstDiff, true, "Ctrl+D"),
            Item(Tr("commit.action.rollback"), () => Rollback(Selected)),
            Item(Tr("commit.action.shelve"), () => Shelve(Selected)),
            Item(T("搁置列表", "Shelf"), () => OpenStash(true)),
            Item(T("贮藏列表", "Stash"), () => OpenStash(false)),
            Item(Tr("ai.menu.reviewLocal"), ReviewLocal),
            new Separator(),
            Toggle(MainWindow.StagingLabel, staging, host.SetStaging),
            Item(T("隐藏面板", "Hide panel"), () => Left(null)),
        ]);
        var header = Columns("*,Auto", Pad(Label(T("本地更改", "Local Changes"), Ink, 13, true), 5, 0),
            Line(1, newGroup = Tool(IconId.Plus, Tr("changelist.new"), () => EditGroup(Target, null)),
                Tool(IconId.Search, T("筛选文件", "Filter files"), () =>
                {
                    fileFilter.IsVisible = !fileFilter.IsVisible;
                    if (fileFilter.IsVisible) fileFilter.Focus(); else fileFilter.Clear();
                }), viewMode, foldTree, more));
        fileFilter.Margin = new(8, 6);
        fileFilter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            fileFilter.Clear();
            fileFilter.IsVisible = false;
            changes.Focus();
            e.Handled = true;
        };
        message.VerticalAlignment = V.Stretch;
        message.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) CommitState();
        };
        message.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                await Guard(() => Commit(false), host);
            }
        };
        amend.Click += async (_, _) => await Guard(Amend, host);
        generate = Tool(IconId.Wand, Tr("ai.message.generate"), GenerateMessage);
        var options = Tool(IconId.Gear, Tr("commit.options"), () => { });
        options.Click += (_, _) => Popup(options,
        [
            Toggle(MainWindow.StagingLabel, staging, host.SetStaging),
            new Separator(),
            Toggle(Tr("commit.option.signOff"), signOff, value => signOff = value),
            Toggle(Tr("commit.option.runHooks"), hooks, value => hooks = value),
            Toggle(Tr("commit.option.aiReview"), AISettings.ReviewBeforeCommit, value => AISettings.ReviewBeforeCommit = value),
        ]);
        commitButton = Btn(Tr("commit.button.commit"), () => Commit(false), true);
        commitPush = Btn(Tr("commit.button.commitAndPush"), () => Commit(true));
        commitButton.HorizontalAlignment = commitPush.HorizontalAlignment = H.Stretch;
        message.MinHeight = 45;
        var footer = Rows("Auto,*,Auto", Columns("*,Auto,Auto", amend, count, generate), message,
            Columns("*,6,*,Auto", commitButton, new Border(), commitPush, options));
        footer.RowSpacing = 7;
        commitBody = Rows("*,Auto,151", Rows("Auto,*", fileFilter, changeBody), Divider(false, 2), Pad(footer, 10, 9));
        commitPanel = Rows("Auto,*", Bar(header), commitBody);
        LayoutCommit();
        partials.Changed += RefreshChecks;
        CommitState();
    }

    Entry[] EntriesFor(Root root) => root.State.Changes.Where(c => !c.IsIgnored() &&
            !(c.IsUntracked() && Roots.Any(other => other != root && RecentProjects.SamePath(other.Folder, root.Key(c.Path)))))
            .Select(c => new Entry(root, c)).ToArray();

    void UpdateChanges()
    {
        var root = Target;
        entries = EntriesFor(root);
        stagedCount = entries.Count(IsStaged);
        var valid = Roots.SelectMany(r => r.State.Changes.Where(c => c.Conflict == null).Select(c => r.Key(c.Path))).ToHashSet(Paths);
        included.IntersectWith(valid);
        partials.Remove(known.Where(k => !valid.Contains(k)).ToArray());
        known.IntersectWith(valid);
        groups.Clear();
        void Add(string id, string name, Changelist? list, Entry[] members, bool conflicts = false, Side side = Side.Changelist)
        {
            if (members.Length == 0 && list == null) return;
            groups.Add(new(root, root.Folder + "|" + id, name, list, members, conflicts, side));
        }
        Add("!", Tr("commit.group.conflicts"), null, entries.Where(f => f.Change.Conflict != null).ToArray(), true);
        if (staging)
        {
            Add("index", T("已暂存", "Staged Changes"), null, entries.Where(IsStaged).ToArray(), side: Side.Index);
            Add("worktree", T("更改", "Changes"), null, entries.Where(IsWorking).ToArray(), side: Side.Worktree);
        }
        else
        {
            var files = entries;
            // A deleted index entry and a newly created file can have the same name.
            var byPath = files.Where(f => !f.Change.IsUntracked()).DistinctBy(f => f.Path).ToDictionary(f => f.Path);
            foreach (var list in root.Groups.Lists)
            {
                var members = list.Paths.Where(byPath.ContainsKey).Select(p => byPath[p]).ToArray();
                if (list.Name == root.Groups.Active)
                    foreach (var file in members.Where(f => !known.Contains(f.Key))) included.Add(file.Key);
                Add("g:" + list.Name, list.Name == CoreApi.DefaultChangelistName() ? Tr("commit.group.changes") : list.Name,
                    list, members);
            }
            Add("?", Tr("commit.group.unversioned"), null, files.Where(f => f.Change.IsUntracked()).ToArray());
        }
        if (!staging) known.UnionWith(entries.Select(f => f.Key));
        collapsed.RemoveWhere(key => !groups.Any(g => key == g.Id || key.StartsWith(g.Id + "\0", StringComparison.Ordinal)));
        RenderChanges();
        CommitState();
        if (message.Text is null or "" && !committing)
        {
            var text = staging ? null : Target.Groups.Lists.FirstOrDefault(g => g.Name == Target.Groups.Active)?.Comment;
            if (!string.IsNullOrWhiteSpace(text)) message.Text = prefill = text;
            if (Target.State.State == RepositoryState.Merging) _ = Guard(PrefillMerge, host);
        }
    }
    async Task PrefillMerge()
    {
        var r = Target;
        var msg = await Task.Run(r.Repo.MergeMessage);
        if (Target == r && Empty(message.Text) == null && msg != null) message.Text = prefill = msg;
    }

    readonly TextBlock emptyChanges = Wrap("", Dim);
    readonly Button viewMode = Tool(IconId.List, T("列表视图", "View as list"), () => { });
    readonly Button foldTree = Tool(IconId.CollapseAll, T("折叠目录", "Collapse folders"), () => { });
    bool treeMode = Settings.GetBool("git.tree", true);
    void RenderChanges()
    {
        var selected = changes.SelectedItems!.OfType<CommitRow>().Select(RowId).ToHashSet();
        var rows = new List<CommitRow>();
        fileQuery.Update(fileFilter.Text);
        foreach (var group in groups)
        {
            var members = fileQuery.Apply(group.Files, f => f.Path);
            if (members.Length == 0 && (fileQuery.Active || staging)) continue;
            var showing = group with { Files = members };
            rows.Add(new(showing, null));
            if (collapsed.Contains(group.Id)) continue;
            string FolderKey(string path) => group.Id + "\0" + path;
            foreach (var node in PathNode<Entry>.Rows(members, f => f.Path, p => collapsed.Contains(FolderKey(p)), treeMode))
            {
                if (node.File is { } file) rows.Add(new(showing, file, node.Depth + 1));
                else rows.Add(new(showing with
                {
                    Id = FolderKey(node.Path), Title = node.Name, Files = node.Members, Group = null,
                }, null, node.Depth + 1, node.Path));
            }
        }
        changes.ItemsSource = rows;
        if (selected.Count > 0)
            foreach (var row in rows.Where(x => selected.Contains(RowId(x)))) changes.SelectedItems!.Add(row);
        if (changes.Parent == null)
        {
            emptyChanges.HorizontalAlignment = H.Center;
            emptyChanges.VerticalAlignment = V.Center;
            changeBody.Child = new Grid { Children = { changes, emptyChanges } };
        }
        emptyChanges.IsVisible = rows.Count == 0;
        emptyChanges.Text = fileQuery.Active ? T("没有匹配的文件", "No matching files") : T("工作区干净", "Working tree clean");
        var collapsedAny = rows.Any(row => row.File == null && collapsed.Contains(row.Parent.Id));
        foldTree.Content = Icons.Create(collapsedAny ? IconId.ExpandAll : IconId.CollapseAll, 15);
        Tip(foldTree, collapsedAny ? T("展开全部", "Expand all") : T("折叠目录", "Collapse folders"));
        foldTree.IsEnabled = rows.Count != 0;
        static string RowId(CommitRow row) => row.Parent.Id + (row.File == null ? "" : "\0file:" + row.File.Path);
    }

    void ChangeViewMode()
    {
        viewMode.Content = Icons.Create(treeMode ? IconId.List : IconId.Tree, 15);
        Tip(viewMode, treeMode ? T("切换到列表", "View as list") : T("切换到目录树", "View as tree"));
    }

    void ToggleFolders()
    {
        var nodes = changes.ItemsSource!.OfType<CommitRow>().Where(row => row.File == null).ToArray();
        if (nodes.Any(row => collapsed.Contains(row.Parent.Id))) collapsed.Clear();
        else
        {
            // Keep the root group visible when folding a directory tree.
            var folders = nodes.Where(row => row.Depth == 1).ToArray();
            collapsed.UnionWith((folders.Length == 0 ? nodes : folders).Select(row => row.Parent.Id));
        }
        RenderChanges();
    }

    bool? Inclusion(Entry[] files)
    {
        int count = files.Count(f => included.Contains(f.Key));
        if (count == 0) return false;
        return count == files.Length && !files.Any(f => partials.IsPartial(f.Key)) ? true : null;
    }

    void RefreshChecks()
    {
        // Keep scroll position, keyboard selection and virtualized containers intact.
        foreach (var item in changes.GetRealizedContainers().OfType<ListBoxItem>())
            if (item.Content is CommitRow row && item.FindDescendantOfType<CheckBox>() is { } box)
                box.IsChecked = Inclusion(row.File is { } file ? [file] : row.Parent.Files);
        CommitState();
    }

    Control CommitRowView(CommitRow row)
    {
        var group = row.Parent;
        var file = row.File;
        Entry[] files = file == null ? group.Files : [file];
        var closed = collapsed.Contains(group.Id);
        Control face;
        if (file != null)
        {
            var change = file.Change;
            var kind = group.Side == Side.Index || change.Unstaged == ChangeKind.Unmodified ? change.Staged : change.Unstaged;
            var detail = treeMode ? null : Path.GetDirectoryName(file.Path)?.Replace('\\', '/');
            face = FileTree.Leaf(file.Path, kind, row.Depth - 1, change.IsSubmodule, group.Conflict, detail);
        }
        else if (row.DirectoryPath is { } directory)
            face = FileTree.Folder(group.Title, closed, row.Depth - 1, directory);
        else
        {
            var title = Label(group.Title, group.Conflict ? Red : Ink, 12.5, true);
            var badge = Label(files.Length.ToString(), Dim, 12, true);
            badge.IsVisible = files.Length > 0;
            face = Columns("20,*,Auto", Icons.Create(closed ? IconId.ChevronRight : IconId.ChevronDown, 13, Dim),
                title, Pad(badge, 6, 0));
        }

        Control content = face;
        if (!group.Conflict && staging)
        {
            var button = Tool(group.Side == Side.Index ? IconId.Minus : IconId.Plus, StageHint(row), () => StageSelected(row), 15);
            button.Focusable = false;
            content = Columns("*,26", face, button);
        }
        else if (!group.Conflict)
        {
            var check = new CheckBox { IsChecked = Inclusion(files), IsEnabled = files.Length > 0, Width = 22, Padding = new(0) };
            check.Click += (_, _) => ToggleFiles(files);
            content = Columns("23,*", check, face);
        }
        content.Height = row.Depth == 0 ? 30 : 26;
        if (row.Depth == 0) return Pad(content, 3, 0, SectionFill);
        return content;
    }

    void Collapse(GroupRow group)
    {
        if (!collapsed.Remove(group.Id)) collapsed.Add(group.Id);
        RenderChanges();
        var row = changes.ItemsSource!.OfType<CommitRow>().FirstOrDefault(r => r.File == null && r.Parent.Id == group.Id);
        if (row != null)
        {
            changes.SelectedItem = row;
            changes.ContainerFromItem(row)?.Focus();
        }
    }

    Task DoubleClickChange(CommitRow row)
    {
        if (row.File == null) return Task.CompletedTask;
        return row.File.Change.IsSubmodule ? OpenModule(row.File.Root, row.File.Path) : OpenRow(row);
    }
    void ToggleFiles(Entry[] files)
    {
        bool include = !files.All(e => included.Contains(e.Key));
        foreach (var file in files.Where(f => f.Change.Conflict == null))
            if (include) included.Add(file.Key); else included.Remove(file.Key);
        RefreshChecks();
    }
    void IncludeAllLines(Entry file)
    {
        included.Add(file.Key);
        partials.Remove([file.Key]);
        if (FindDoc(file.Root, "local:" + file.Path)?.Diff is { } diff) diff.IncludeAll();
    }
    Task OpenRow(CommitRow row) => row.File is { } f ? ChangeDiff(f, row.Parent.Side) : Sync(() => Collapse(row.Parent))();

    Task FirstDiff()
    {
        var row = changes.SelectedItem as CommitRow;
        var file = row?.File ?? row?.Parent.Files.FirstOrDefault() ?? Included.FirstOrDefault() ?? entries.FirstOrDefault();
        return file == null ? Task.CompletedTask : ChangeDiff(file, row?.Parent.Side ??
            (staging && file.Change.Conflict == null ? IsStaged(file) ? Side.Index : Side.Worktree : Side.Changelist));
    }

    IEnumerable<Control> ChangeMenu()
    {
        if (changes.SelectedItem is not CommitRow row) yield break;
        var files = Selected;
        var root = row.Parent.Root;
        if (row.Depth == 0 && row.Parent.Group is Changelist list)
        {
            yield return Item(Tr("changelist.new"), () => EditGroup(root, null));
            yield return Item(Tr("changelist.edit"), () => EditGroup(root, list));
            yield return Item(Tr("changelist.setActive"), async () =>
            {
                await Change(root, Tr("changelist.setActive"), r => r.SetActiveChangelist(list.Name));
                if (Empty(message.Text) == null || message.Text == prefill) message.Text = prefill = list.Comment;
            }, list.Name != root.Groups.Active);
            yield return Item(Tr("changelist.delete"), async () =>
            {
                if (await Forms.Confirm(host, Tr("changelist.delete"), list.Name))
                    await Change(root, Tr("changelist.delete"), r => r.RemoveChangelist(list.Name));
            }, root.Groups.Lists.Length > 1);
            yield return new Separator();
        }
        if (row.Parent.Conflict)
        {
            yield return Item(Tr("git.action.resolveConflicts"), () => Conflicts(root, row.File?.Path));
            yield break;
        }
        if (staging && files.Length > 0)
        {
            yield return Item(StageHint(row), () => StageSelected(row), true, "Space");
            if (row.Parent.Side == Side.Worktree && files.Any(f => !f.Change.IsUntracked() && !f.Change.IsSubmodule))
                yield return Item(T("放弃未暂存的更改", "Discard Unstaged Changes"), DiscardWorking);
            if (row.File != null) yield return new Separator();
        }
        if (row.File is { } f)
        {
            yield return Item(Tr("commit.action.showDiff"), () => ChangeDiff(f, row.Parent.Side));
            yield return Item(Tr("commit.action.jumpToSource"), () => OpenFile(root, f.Path), !f.Change.IsDeleted());
            yield return Item(Tr("git.action.showHistory"), () => FileHistory(root, f.Path), !f.Change.IsUntracked());
            yield return Item(T("复制路径", "Copy path"), () => CopyText(this, f.Path));
            yield return Item(T("在文件夹中显示", "Reveal in folder"), () => MainWindow.Reveal(root.Resolve(f.Path)));
            if (staging) yield break;
            if (partials.IsPartial(f.Key))
                yield return Item(T("恢复整文件提交", "Include all lines"), () => IncludeAllLines(f));
            yield return new Separator();
        }
        if (files.Length == 0 || staging) yield break;
        yield return Item(T("切换勾选", "Toggle inclusion"), () => ToggleFiles(files), true, "Space");
        if (files.All(x => !x.Change.IsUntracked() && x.Root == root))
        {
            var names = files.Select(x => x.Path).ToArray();
            var move = root.Groups.Lists.Select(l => (Control)Item(l.Name,
                () => Change(root, Tr("changelist.move"), r => r.MoveToChangelist(names, l.Name)))).ToList();
            move.Add(Item(Tr("changelist.new"), () => EditGroup(root, null, names)));
            yield return Sub(Tr("changelist.move"), [.. move]);
        }
        yield return Item(Tr("commit.action.rollback"), () => Rollback(files));
        yield return Item(Tr("commit.action.shelve"), () => Shelve(files));
        yield return Item(Tr("stash.action.stashSelected"), () => Stash(files));
        yield return Item(Tr("patch.menu.createSelected"), () => ExportPatch(root, files.Select(x => x.Path).ToArray()), files.All(x => x.Root == root));
    }

    async Task EditGroup(Root root, Changelist? list, string[]? move = null)
    {
        var name = Input(null, list?.Name);
        var comment = Input(null, list?.Comment, true);
        var active = Check(T("设为活动更改列表", "Set active"), root.Groups.Active == list?.Name);
        var title = Tr(list == null ? "changelist.new.title" : "changelist.edit.title");
        if (!await Forms.Show(host, title, Stack(10, Forms.Field(T("名称", "Name"), name),
            Forms.Field(T("说明", "Comment"), comment), active), focus: name,
            validate: () => Empty(name.Text) == null ? T("请填写名称", "Name required") : null)) return;
        var newName = name.Text!.Trim();
        var text = comment.Text ?? "";
        var makeActive = active.IsChecked == true;
        await Change(root, title, repo =>
        {
            if (list == null) repo.AddChangelist(newName, text, makeActive);
            else
            {
                repo.EditChangelist(list.Name, newName, text);
                if (makeActive) repo.SetActiveChangelist(newName);
            }
            if (move != null) repo.MoveToChangelist(move, newName);
        });
    }

    async Task Rollback(Entry[] files)
    {
        if (staging)
        {
            await DiscardWorking();
            return;
        }
        if (files.Length == 0) files = entries;
        var choices = files.Where(x => !x.Change.IsUntracked() && x.Change.Conflict == null)
            .ToDictionary(x => x, x => Check(x.Root.Name + " / " + x.Path, true));
        if (choices.Count == 0) { Notice(T("没有可回滚的文件", "No files to roll back")); return; }
        var delete = Check(T("同时删除新增文件", "Also delete newly added files"));
        string title = Tr("commit.action.rollback");
        if (!await Forms.Show(host, title, Stack(9, Wrap(T("以下文件在工作区和暂存区的修改将丢失。", "Working tree and index changes to these files will be lost."), Yellow),
            Stack(3, [.. choices.Values]), delete), title, 620)) return;
        var chosen = choices.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToArray();
        var remove = delete.IsChecked == true;
        await Run(title, async () =>
        {
            foreach (var group in chosen.GroupBy(f => f.Root))
            {
                await Task.Run(() => group.Key.Repo.Rollback(group.Select(e => e.Path).ToArray(), remove));
                partials.Remove(group.Select(e => e.Key));
            }
            Notice(Tr("rollback.done", chosen.Length));
        });
    }

    bool CanFinishMerge => Target.State.State == RepositoryState.Merging &&
        Target.State.Changes.All(c => c.Conflict == null);

    void CommitState()
    {
        int total = staging ? stagedCount : entries.Count(e => included.Contains(e.Key));
        count.Text = staging ? T($"已暂存 {total}", $"{total} staged") : $"{total} / {entries.Length}";
        count.IsVisible = total > 0;
        bool enabled = !committing && !Busy && Empty(message.Text) != null && (total > 0 || amend.IsChecked == true || CanFinishMerge);
        commitButton.IsEnabled = commitPush.IsEnabled = enabled;
        generate.IsEnabled = !committing && !Busy && total > 0;
        amend.IsEnabled = !committing && Target.State.Branch.Oid != null && Target.State.State == RepositoryState.Normal;
        if (!committing && !amend.IsEnabled) amend.IsChecked = false;
    }
    async Task Amend()
    {
        if (amend.IsChecked != true)
        {
            if (message.Text == prefill) message.Text = beforeAmend ?? "";
            CommitState();
            return;
        }
        beforeAmend = message.Text;
        var text = await Task.Run(Target.Repo.LastCommitMessage);
        if (amend.IsChecked == true && message.Text == beforeAmend && text != null)
            message.Text = prefill = text;
        CommitState();
    }

    async Task Commit(bool pushAfter)
    {
        if (committing || Busy || !commitButton.IsEnabled) return;
        var fromIndex = staging;
        var chosen = Included;
        var text = message.Text!;
        var amendLast = amend.IsChecked == true;
        var plans = chosen.GroupBy(x => x.Root).ToDictionary(g => g.Key, g => g.ToList());
        if (plans.Count == 0 && (amendLast || CanFinishMerge)) plans.Add(Target, []);
        if (plans.Count == 0) return;
        if (plans.Count > 1 && !await Forms.Confirm(host, Tr("git.action.commit"),
            string.Join("\n", plans.Select(p => $"{p.Key.Name}  ·  {p.Key.Branch}    ({p.Value.Count})")))) return;
        committing = true;
        CommitState();
        var sent = new List<Root>();
        try
        {
            var batch = new List<(Root Root, CommitOptions Options)>();
            foreach (var (root, files) in plans)
            {
                var paths = files.Select(x => x.Path).ToList();
                if (!fromIndex && files.Any(f => IsDirty(f.Key)))
                    throw new InvalidOperationException(T("请先保存选中的文件。", "Save the selected editors first."));
                if (root.State.State != RepositoryState.Normal &&
                    ((!fromIndex && files.Any(f => partials.IsPartial(f.Key))) || root.State.Changes.Any(c => c.Conflict != null)))
                    throw new InvalidOperationException(T("请先解决冲突，并取消部分提交。", "Resolve conflicts and clear partial selections first."));
                if (!fromIndex && root.State.State != RepositoryState.Normal && !await Forms.Confirm(host, Tr("git.action.commit"),
                    T("此操作将提交整个索引，包括已暂存的其他变更。", "This operation commits the entire index including other staged changes."))) return;
                if (AISettings.ReviewBeforeCommit && files.Count > 0 && !await PreCommitReview(root, paths.ToArray(), fromIndex)) return;
                if (fromIndex)
                {
                    batch.Add((root, new(text, [.. paths], amendLast, signOff, !hooks, null, [])));
                    continue;
                }
                var parts = new List<PartialFile>();
                foreach (var f in files)
                {
                    if (partials.Get(f.Key)?.Copy() is not { } selection) continue;
                    var (oldText, newText) = await Task.Run(() => LocalTexts(f));
                    if (selection.Text != newText || selection.Base != oldText)
                        throw new InvalidOperationException(Tr("commit.partial.stale.message", f.Path));
                    string content = await Task.Run(() => selection.Content);
                    if (content == selection.Base) paths.Remove(f.Path);
                    else parts.Add(new(f.Path, content));
                }
                if (paths.Count > 0 || amendLast || (root == Target && CanFinishMerge))
                    batch.Add((root, new(text, [.. paths], amendLast, signOff, !hooks, null, [.. parts])));
            }
            if (batch.Count == 0) { Notice(Tr("commit.partial.nothing"), true); return; }
            await Run(Tr("git.action.commit"), async () =>
            {
                foreach (var (root, options) in batch)
                {
                    if (amendLast && root.State.Branch.Oid is { } head && await Task.Run(() => root.Repo.IsPushed(head)) &&
                        !await Forms.Confirm(host, Tr("commit.amend"), T("该提交已推送，仍要修改吗？", "This commit was already pushed. Amend it?"))) return;
                    var result = await Task.Run(() => fromIndex ? root.Repo.CommitStaged(options) : root.Repo.Commit(options));
                    sent.Add(root);
                    var done = options.Paths.Select(root.Key).ToArray();
                    await CloseChangeDiffs(root, options.Paths);
                    included.ExceptWith(done);
                    partials.Remove(done);
                    Notice($"{root.Name}   ·   {ShortId(result.Hash)}   {result.Subject}   ({result.FileCount})");
                }
                if (text == message.Text) message.Clear();
                amend.IsChecked = false;
                beforeAmend = prefill = null;
            });
            if (pushAfter && sent.Count == batch.Count) await PushRoots(sent);
        }
        finally { committing = false; CommitState(); }
    }
}
