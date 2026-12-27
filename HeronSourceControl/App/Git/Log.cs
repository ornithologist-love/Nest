namespace GitDeck.Desktop;

internal sealed class GraphCell : Control
{
    readonly GraphRow graph;
    readonly bool head;
    public GraphCell(GraphRow graph, bool head)
    {
        this.graph = graph;
        this.head = head;
        Width = 8 + Math.Max(1, graph.Width) * 14;
        Height = 25;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }
    public override void Render(DrawingContext context)
    {
        static double X(uint lane) => 10 + 14 * lane;
        double h = Bounds.Height;
        foreach (var edge in graph.Edges)
        {
            double from = edge.Part == EdgePart.Bottom ? h / 2 : 0;
            double to = edge.Part == EdgePart.Top ? h / 2 : h;
            context.DrawLine(new Pen(new SolidColorBrush(GraphPalette.Color(edge.Color)), 1.6),
                new(X(edge.FromLane), from), new(X(edge.ToLane), to));
        }
        var fill = new SolidColorBrush(GraphPalette.Color(graph.Color));
        var center = new Point(X(graph.Lane), h / 2);
        context.DrawEllipse(fill, null, center, 3.9, 3.9);
        if (head) context.DrawEllipse(null, new Pen(fill, 1.25), center, 6, 6);
    }
}

internal sealed partial class WorkspaceView
{
    sealed record Revision(Root Root, LogCommit Entry);
    sealed record LogRef(Root? Owner, string? Name, string Label);
    readonly TextBox query = Input(T("文本或哈希", "Text or hash"));
    readonly Border details = new(), logBranches = new();
    readonly TextBlock logEmpty = Label("", Dim);
    ListBox logList = null!;
    Grid logPanel = null!;
    Button loadMore = null!;
    LogRef logRef = new(null, "HEAD", "HEAD");
    string? author, filterPath;
    long? since, until;
    int logVersion, detailsVersion, searchVersion;
    uint limit = 250;
    LogOrder order = LogOrder.Topological;
    bool detailsVisible = true, treeDetails = true, regex, matchCase;
    readonly SemaphoreSlim logGate = new(1, 1);
    string LogTitle => T("提交历史", "History");
    readonly Border logContent = new(), historyBody = new();

    void BuildLog()
    {
        logList = List<Revision>(RevisionRow, true);
        logList.SelectionChanged += async (_, _) => await Guard(LoadDetails, host);
        Activate<Revision>(logList, ShowCommitPatch);
        MenuFor(logList, () => HistoryMenu(logList.SelectedItems!.OfType<Revision>().ToArray()));
        query.MinWidth = 58;
        query.HorizontalAlignment = H.Stretch;
        query.VerticalAlignment = V.Center;
        query.TextChanged += async (_, _) =>
        {
            int id = ++searchVersion;
            await Task.Delay(285);
            if (id == searchVersion && !disposed) await Guard(() => LoadLog(true), host);
        };
        query.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; ++searchVersion; await Guard(() => LoadLog(true), host); }
            if (e.Key == Key.Escape) query.Clear();
        };
        MenuFor(query, () =>
        [
            Toggle(T("正则表达式", "Regular expression"), regex, value => { regex = value; ReloadLog(); }),
            Toggle(T("区分大小写", "Match case"), matchCase, value => { matchCase = value; ReloadLog(); }),
        ]);
        var split = Divider(true, 2);
        var more = Flat("···", () => { });
        more.Click += (_, _) => Popup(more,
        [
            Toggle(T("显示详情", "Show details"), detailsVisible, ShowDetails),
            Toggle(T("按日期排序", "Order by date"), order == LogOrder.Date, value =>
            {
                order = value ? LogOrder.Date : LogOrder.Topological;
                ReloadLog();
            }),
            Toggle(T("在底部显示日志", "Dock log at bottom"), logBelow, SetLogLocation),
            Toggle(T("正则表达式", "Regular expression"), regex, v => { regex = v; ReloadLog(); }),
            Toggle(T("区分大小写", "Match case"), matchCase, v => { matchCase = v; ReloadLog(); }),
            Item(T("跳转到提交", "Go to commit"), JumpDialog),
            Item(T("刷新", "Refresh"), () => Refresh()),
        ]);
        var toolbar = LogToolbar(more);
        loadMore = Flat(T("加载更多", "Load more"), async () => { limit += 250; await LoadLog(); });
        loadMore.HorizontalAlignment = H.Center;
        loadMore.IsVisible = false;
        logEmpty.HorizontalAlignment = H.Center;
        var table = new Grid { Children = { logList, logEmpty } };
        var inner = Rows("Auto,*,Auto", toolbar, table, loadMore);
        historyBody.Child = inner;
        logContent.Child = historyBody;
        logPanel = Columns("Auto,*,Auto,296", logBranches, logContent, split, details);
        logPanel.ColumnDefinitions[1].MinWidth = 260;
        logPanel.ColumnDefinitions[3].MinWidth = 155;
        logPanel.SizeChanged += (_, _) =>
        {
            var size = logPanel.Bounds.Width;
            if (size < 690 && size > 0) SetDetailColumn(false);
            else SetDetailColumn(detailsVisible);
            if (size < 880) logBranches.Child = null;
        };
        void SetDetailColumn(bool show)
        {
            if (details.IsVisible == show) return;
            details.IsVisible = split.IsVisible = show;
            logPanel.ColumnDefinitions[3].MinWidth = show ? 155 : 0;
            logPanel.ColumnDefinitions[3].Width = new(show ? 296 : 0);
        }
        void ShowDetails(bool value)
        {
            detailsVisible = value;
            if (value && logPanel.Bounds.Width < 690)
            {
                if (right.IsVisible) ShowAI(false);
                if (leftKey != null) Left(null);
            }
            SetDetailColumn(value);
        }
    }

    Control RevisionRow(Revision row)
    {
        var c = row.Entry;
        bool head = row.Root.State.Branch.Oid == c.Hash;
        var subject = Label(c.Subject, Ink, 13, head);
        var refs = Line(3);
        foreach (var r in c.Refs.Take(2))
        {
            var caption = Label(r.Name, Ink, 11);
            caption.MaxWidth = 105;
            refs.Children.Add(Pad(caption, 5, 1, RefStyle.Background(r.Kind)));
        }
        var name = Label(c.AuthorName, Dim, 12);
        var date = Label(LogDates.Short(c.AuthorTime), Dim, 12);
        var line = Columns("Auto,Auto,*,Auto,Auto", new GraphCell(c.Graph, head), refs, Pad(subject, 5, 0), name, date);
        date.Width = 122;
        line.SizeChanged += (_, _) =>
        {
            var width = line.Bounds.Width;
            date.IsVisible = width >= 500;
            name.IsVisible = width >= 380;
            name.Width = Math.Clamp(width * .17, 86, 144);
            refs.MaxWidth = Math.Max(45, Math.Min(235, width * .3));
        };
        line.Height = 25;
        return Tip(line, $"{c.Hash}   {row.Root.Name}\n{c.Subject}\n{c.AuthorName} <{c.AuthorEmail}>   {LogDates.Detailed(c.AuthorTime)}");
    }

    void ToggleLogBranches()
    {
        if (logBranches.Child != null) { logBranches.Child = null; return; }
        if (logPanel.Bounds.Width < 880) { Left("branches", true); return; }
        logBranches.Child = new Border { Width = 196, Child = BranchPanel(), BorderBrush = Rule, BorderThickness = new(0,0,1,0) };
    }

    void ReloadLog() => _ = Guard(() => LoadLog(true), host);
    async Task LoadLog(bool reset = false)
    {
        if (reset) limit = 250;
        var id = ++logVersion;
        var root = Target;
        string? text = Empty(query.Text);
        bool hash = text is { Length: >= 4 and <= 64 } && text.All(Uri.IsHexDigit);
        bool usePattern = regex && text != null;
        var filter = new LogFilter(logRef.Name is { } rev ? [rev] : [], author == null ? [] : [author],
            since, until, filterPath == null ? [] : [filterPath], hash || usePattern || matchCase ? null : text, order, limit);
        await logGate.WaitAsync();
        try
        {
            if (id != logVersion || disposed) return;
            var pattern = usePattern ? new System.Text.RegularExpressions.Regex(text!,
                matchCase ? System.Text.RegularExpressions.RegexOptions.None : System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(120)) : null;
            // Graph lanes are meaningful only within one repository, in Git's original order.
            var page = root.State.Branch.Oid == null && filter.Revisions is ["HEAD"]
                ? new LogPage([], false) : await Task.Run(() => root.Repo.Log(filter));
            if (id != logVersion || disposed || root != Target) return;
            var previous = logList.SelectedItem as Revision;
            var entries = page.Commits.Select(c => new Revision(root, c)).ToArray();
            foreach (var r in entries) authors[r.Entry.AuthorName] = r.Entry.AuthorEmail;
            if (hash) entries = entries.Where(x => x.Entry.Hash.StartsWith(text!, StringComparison.OrdinalIgnoreCase) ||
                x.Entry.Subject.Contains(text!, StringComparison.OrdinalIgnoreCase)).ToArray();
            else if (pattern != null) entries = entries.Where(x => pattern.IsMatch(x.Entry.Subject)).ToArray();
            else if (matchCase && text != null) entries = entries.Where(x => x.Entry.Subject.Contains(text)).ToArray();
            logList.ItemsSource = entries;
            logEmpty.Text = entries.Length == 0 ? T("没有匹配的提交", "No matching commits") : "";
            loadMore.IsVisible = page.HasMore;
            logList.SelectedItem = entries.FirstOrDefault(x => x.Root == previous?.Root && x.Entry.Hash == previous.Entry.Hash)
                ?? entries.FirstOrDefault(x => x.Root.State.Branch.Oid == x.Entry.Hash) ?? entries.FirstOrDefault();
            if (logList.SelectedItem == null) details.Child = null;
            if (logBranches.Child != null) { logBranches.Child = null; ToggleLogBranches(); }
        }
        catch (Exception e) when (e is CoreException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            if (id == logVersion)
            {
                logList.ItemsSource = null;
                logEmpty.Text = L10n.Message(e);
                loadMore.IsVisible = false;
            }
        }
        finally { logGate.Release(); if (!disposed && id == logVersion) UpdateLocation(); }
    }
    void SetRef(LogRef value)
    {
        if (value.Owner != null && value.Owner != Target) SelectRoot(value.Owner);
        logRef = value;
        updateFilters();
        ShowLog();
        ReloadLog();
    }
    void ResetHistory()
    {
        ++logVersion;
        ++detailsVersion;
        logList.ItemsSource = null;
        details.Child = null;
        authors.Clear();
        logEmpty.Text = T("正在读取提交…", "Loading commits…");
        ResetFilters();
        logRef = new(Target, "HEAD", "HEAD");
        updateFilters();
        ReloadLog();
    }

    void ResetFilters()
    {
        query.Clear();
        author = filterPath = null;
        since = until = null;
        dateLabel = null;
        updateFilters();
        regex = matchCase = false;
    }
    void ClearLogFilters()
    {
        ResetFilters();
        SetRef(new(Target, "HEAD", "HEAD"));
    }
    Task JumpDialog()
    {
        ShowLog();
        var hash = Input(T("输入提交哈希", "Commit hash"));
        var root = Target;
        async Task Jump()
        {
            if (Empty(hash.Text) is not { } value) return;
            host.HideDropdown(true);
            await JumpTo(root, value);
        }
        hash.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Guard(Jump, host);
        };
        var content = Columns("*,Auto", hash, Btn(T("跳转", "Go"), Jump, true));
        host.ShowDropdown(query, content, hash, 332);
        return Task.CompletedTask;
    }

    async Task JumpTo(Root root, string hash)
    {
        ShowLog();
        if (logList.Items.OfType<Revision>().FirstOrDefault(x => x.Root == root &&
            x.Entry.Hash.StartsWith(hash, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            logList.SelectedItem = row;
            logList.ScrollIntoView(row);
            logList.Focus();
            return;
        }
        var d = await Task.Run(() => root.Repo.CommitDetails(hash));
        ResetFilters();
        SetRef(new(root, d.Hash, ShortId(d.Hash)));
    }

    async Task LoadDetails()
    {
        int id = ++detailsVersion;
        if (logList.SelectedItem is not Revision row) { details.Child = null; return; }
        await Task.Delay(75);
        if (disposed || id != detailsVersion) return;
        var repo = row.Root.Repo;
        var d = await Task.Run(() => repo.CommitDetails(row.Entry.Hash));
        if (id != detailsVersion || disposed) return;
        var branchList = Wrap("", Jade);
        var copy = CopyButton(T("复制完整提交哈希", "Copy full commit hash"), () => Task.FromResult(d.Hash));
        copy.VerticalAlignment = V.Top;
        var authorInfo = Wrap(Tr("log.details.author", ShortId(d.Hash), d.AuthorName, d.AuthorEmail, LogDates.Detailed(d.AuthorTime)), Dim);
        authorInfo.Margin = new(2, 4, 0, 0);
        var info = Stack(8, new SelectableTextBlock
        {
            Text = d.Message.Trim(), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
            Foreground = Ink, FontSize = 13,
        }, Columns("Auto,*", copy, authorInfo));
        if (d.AuthorTime != d.CommitterTime || d.AuthorEmail != d.CommitterEmail)
            info.Children.Add(Wrap(Tr("log.details.committer", d.CommitterName, LogDates.Detailed(d.CommitterTime)), Dim));
        info.Children.Add(branchList);
        MenuFor(copy, () => [
            Item(T("复制提交哈希", "Copy commit hash"), () => CopyText(this, d.Hash)),
            Item(T("复制提交消息", "Copy commit message"), () => CopyText(this, d.Message.TrimEnd('\r', '\n'))),
            Item(T("复制哈希和提交消息", "Copy hash and message"), () => CopyText(this, CommitText(d.Hash, d.Message)))
        ]);
        var links = Line(4);
        foreach (var hash in d.Parents) links.Children.Add(Flat("↰ " + ShortId(hash), () => JumpTo(row.Root, hash)));
        if (links.Children.Count > 0) info.Children.Add(links);
        var files = ChangeList(row.Root, d.Files,
            file => CommitDiff(row.Root, d.Hash, d.Parents.FirstOrDefault(), file), treeDetails);
        var tools = Bar(Columns("*,Auto", Label(T($"{d.Files.Length} 个文件", $"{d.Files.Length} files"), Ink, 12, true),
            Line(1, Tool(IconId.Folder, T("切换目录树", "Toggle folders"), async () => { treeDetails = !treeDetails; await LoadDetails(); }),
                Tool(IconId.Diff, T("查看补丁", "Show patch"), () => ShowCommitPatch(row)),
                Tool(IconId.Sparkles, Tr("log.menu.aiReview"), () => Review(row.Root, new ReviewScope.Commits([d.Hash]))))));
        details.Child = Rows("Auto,*,Auto,0.68*", tools, files, Divider(false, 2), Scroll(Pad(info, 12, 10)));
        var branches = await Task.Run(() => repo.BranchesContaining(d.Hash));
        if (id != detailsVersion || disposed) return;
        branchList.Text = branches.Length == 0 ? Tr("log.details.noBranches") : string.Join(", ", branches.Take(6));
        if (branches.Length > 6)
            info.Children.Add(Flat(T($"显示全部 {branches.Length} 个分支", $"Show all {branches.Length} branches"),
                () => Forms.Alert(host, Tr("git.action.branches"), string.Join("\n", branches))));
    }
    async Task ShowCommitPatch(Revision row)
    {
        var patch = await Task.Run(() => row.Root.Repo.CreatePatchFromCommits([row.Entry.Hash]));
        ShowText(row.Root, ShortId(row.Entry.Hash) + ".patch", patch);
    }

    ListBox ChangeList(Root root, ChangedFile[] files, Func<ChangedFile, Task> open, bool tree = true)
    {
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var list = List<PathNode<ChangedFile>>(node => node.File is { } file
            ? FileTree.Leaf(file.Path, file.Kind, node.Depth, root.HasModule(file.Path),
                detail: tree ? null : Path.GetDirectoryName(file.Path)?.Replace('\\', '/'))
            : FileTree.Folder(node.Name, closed.Contains(node.Path), node.Depth, node.Path));
        void Render(string? folder = null)
        {
            var rows = PathNode<ChangedFile>.Rows(files, file => file.Path, closed.Contains, tree).ToArray();
            list.ItemsSource = rows;
            if (folder == null) return;
            list.SelectedItem = rows.FirstOrDefault(r => r.File == null && r.Path == folder);
            if (list.SelectedItem != null) list.ContainerFromItem(list.SelectedItem)?.Focus();
        }
        Task ActivateNode(PathNode<ChangedFile> node)
        {
            if (node.File is { } file) return open(file);
            if (!closed.Add(node.Path)) closed.Remove(node.Path);
            Render(node.Path);
            return Task.CompletedTask;
        }
        Render();
        FileTree.Connect<PathNode<ChangedFile>>(list, row => row.Depth, row => row.File == null,
            row => closed.Contains(row.Path), ActivateNode);
        MenuFor(list, () => list.SelectedItem is PathNode<ChangedFile> { File: { } file } ?
        [
            Item(Tr("commit.action.showDiff"), () => open(file)),
            Item(Tr("commit.action.jumpToSource"), () => OpenFile(root, file.Path), File.Exists(root.Resolve(file.Path))),
            Item(Tr("git.action.showHistory"), () => FileHistory(root, file.Path)),
            Item(T("复制路径", "Copy path"), () => CopyText(this, file.Path)),
        ] : []);
        return list;
    }

    static string CommitText(string hash, string message) => (hash + " " + message).TrimEnd();

    IEnumerable<Control> HistoryMenu(Revision[] rows)
    {
        if (rows.Length == 0 || rows.Any(c => c.Root != rows[0].Root)) yield break;
        var r = rows[0].Root;
        var c = rows[0].Entry;
        bool single = rows.Length == 1;
        var selected = rows.Select(x => x.Entry.Hash).ToHashSet();
        var hashes = logList.Items.OfType<Revision>().Where(x => x.Root == r && selected.Contains(x.Entry.Hash))
            .Select(x => x.Entry.Hash).ToArray();
        var oldestFirst = hashes.Reverse().ToArray();
        yield return Item(T("复制提交哈希", "Copy commit hash"), () => CopyText(this, string.Join("\n", hashes)));
        if (single)
            yield return Item(T("复制哈希和提交消息", "Copy hash and message"), async () =>
            {
                var details = await Task.Run(() => r.Repo.CommitDetails(c.Hash));
                await CopyText(this, CommitText(details.Hash, details.Message));
            });
        yield return Item(Tr("log.menu.checkout"), () => Checkout(r, c.Hash, null), single);
        yield return Item(Tr("log.menu.newBranch"), () => NewBranch(r, c.Hash), single);
        yield return Item(Tr("log.menu.newTag"), () => NewTag(r, c.Hash), single);
        yield return new Separator();
        yield return Item(Tr("log.menu.createPatch"), () => ExportPatch(r, [], oldestFirst));
        yield return Item(Tr("log.menu.aiReview"), () => Review(r, new ReviewScope.Commits(oldestFirst)));
        yield return Item(Tr("log.menu.cherryPick"), () => Replay(r, oldestFirst, false));
        yield return Item(Tr("log.menu.revert"), () => Replay(r, hashes, true));
        yield return new Separator();
        yield return Item(Tr("log.menu.reset"), () => Reset(r, c), single);
        yield return Item(Tr("log.menu.undoCommit"), () => Undo(r, c), single && c.Hash == r.State.Branch.Oid);
        yield return Item(Tr("log.menu.editMessage"), () => EditMessage(r, c), single);
        yield return Item(Tr("log.menu.drop"), () => DropCommits(r, hashes));
        yield return Item(Tr("log.menu.interactiveRebase"), () => InteractiveRebase(r, c.Hash), single);
    }
}
