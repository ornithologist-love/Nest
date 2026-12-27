namespace GitDeck.Desktop;

internal sealed partial class ScopeView : UserControl, IDisposable
{
    readonly MainWindow host;
    ChangeSource source;
    ChangeScope scope;
    readonly Border heading = new(), documents = new(), status = new();
    readonly Grid body;
    readonly GridSplitter splitter;
    readonly ListBox tree;
    bool shelfExpanded;
    bool pinned, disposed;
    bool openingSubmit;
    string? submitNotice;
    public string Caption => scope.TabTitle;
    public long LastUsed { get; set; }
    public bool HasKeptFiles => open.Any(d => d.Keep);
    sealed record TreeRow(ChangeSection Section, PathNode<ReviewFile>? Node = null, int Count = 0)
    {
        public ReviewFile? File => Node?.File;
        public int Depth => Node == null ? 0 : Node.Depth + 1;
        public (ChangeLayer Section, string Path) Key => (Section.ID, Node?.Path ?? "");
    }

    public ScopeView(MainWindow window, ChangeSource source, ChangeScope scope)
    {
        host = window;
        this.source = source;
        this.scope = scope;
        previous = Tool(IconId.ChevronUp, T("上一个文件", "Previous file") + "   Alt+↑", () => MoveFile(-1), 15);
        next = Tool(IconId.ChevronDown, T("下一个文件", "Next file") + "   Alt+↓", () => MoveFile(1), 15);
        treeButton = Tool(IconId.Tree, T("树形", "Tree"), () => SetFileLayout(true, remember: true), 15);
        listButton = Tool(IconId.List, T("列表", "List"), () => SetFileLayout(false, remember: true), 15);
        revertButton = Tool(IconId.Rollback, T("还原所选文件 (Revert)…", "Revert selected files…"),
            () => RevertSelected(OpenedSelection()), 15);
        ShowFileLayout();
        tree = List<TreeRow>(RenderRow, multiple: scope.ID.Change.HasValue);
        tree.SelectionChanged += (_, _) => UpdateRevert();
        FileTree.Connect<TreeRow>(tree, row => row.Depth, row => row.File == null, Closed,
            row => row.File is { } file ? OpenFile(file, false) : Toggle(row),
            row => row.File is { Module: true, Open: { } open } ? open() :
                row.File is { } file ? OpenFile(file, true) : Task.CompletedTask, pinOnEnter: true);
        tree.KeyUp += (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down && tree.SelectedItem is TreeRow { File: { } file })
                _ = OpenFile(file, false);
        };
        splitter = Divider(width: 2);
        splitter.DragCompleted += (_, _) => Settings.Set("review.files", tree.Bounds.Width);
        var filePanel = Rows("Auto,*", FileFilter(), new Grid { Children = { tree, status } });
        body = Columns("*,Auto,0", filePanel, splitter, documents);
        body.SizeChanged += (_, _) => Fit();
        Content = Rows("Auto,*", heading, body);
        Background = Base;
        AttachedToVisualTree += (_, _) => { poll.Start(); CheckFile(); };
        DetachedFromVisualTree += (_, _) => poll.Stop();
        poll.Tick += (_, _) => { if (host.IsActive) CheckFile(); };
        RenderTree();
        Fit();
    }

    internal void Activate(bool isPin)
    {
        pinned = isPin;
        SetFileLayout(Settings.GetBool("review.tree", true));
        RenderHeading();
        foreach (var shelf in scope.Sections.Where(s => s.Load != null && s.Status == null &&
                     (active?.File.ID.Version == s.ID ||
                      (scope.ShelfOnly || shelfExpanded) && !Folds.Contains((s.ID, "")))))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && IsLoaded && scope.Sections.Contains(shelf)) _ = shelf.Load!();
            }, DispatcherPriority.Background);
        }
        CheckFile();
    }

    void RenderHeading()
    {
        var name = Label(source.Name, Ink, 13, true);
        if (source.Provider.MultipleScopes) name.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        name.MaxWidth = Math.Max(170, host.ClientSize.Width * .28);
        var context = Columns("Auto,Auto,Auto,*", name, Pad(Label("/", Dim), 8, 0),
            Label(source.Provider.Name, Jade, 12), Pad(Label(source.Location, Dim, 12), 8, 0));
        var actions = Line(4, Tool(IconId.Refresh, T("刷新", "Refresh") + "   F5", Refresh));
        if (scope.OpenSubmit != null)
        {
            var button = Flat("", () => OpenSubmit(SubmitSelection()));
            button.IsEnabled = !openingSubmit;
            button.Content = Line(5, Icons.Create(IconId.External, 15),
                Label(openingSubmit ? T("正在核对…", "Checking…") : T("核对并提交…", "Review and submit…"), Ink, 13, true));
            actions.Children.Add(Tip(button, T("核对文件后保存，或在 P4V 中确认提交", "Review files, then save or confirm in P4V")));
        }
        actions.Children.Add(Flat(source.Provider.Action, source.Manage));
        if (!pinned)
        {
            var pin = Flat(T("固定为标签", "Pin tab"), () => host.Pin(scope.ID));
            pin.Foreground = Jade;
            actions.Children.Add(pin);
        }
        var title = Columns("*,Auto", Tip(context, source.Name + "\n" + source.Detail), actions);
        Control summary = Label(scope.Title, Ink, 16, true);
        if (scope.ID.Change is > 0 and int number)
        {
            var message = (scope.Description ?? scope.Summary).TrimEnd('\r', '\n');
            var text = string.IsNullOrWhiteSpace(message) ? scope.Title : scope.Title + " " + message;
            var hint = T("复制 CL 编号和描述", "Copy CL number and description");
            var copy = CopyButton(hint, () => Task.FromResult(text));
            copy.Margin = new(5, 0, 0, 0);
            var description = Label(scope.Summary, Ink, 16, true);
            if (!string.IsNullOrWhiteSpace(scope.Summary)) description.Margin = new(12, 0, 0, 0);
            summary = Tip(Columns("Auto,*,Auto", summary, description, copy), text);
            summary.HorizontalAlignment = H.Left;
            MenuFor(summary, () => [
                Item(hint, () => CopyText(this, text)),
                Item(T("复制 CL 编号", "Copy CL number"), () => CopyText(this, number.ToString())),
                Item(T("复制描述", "Copy description"), () => CopyText(this, message), message.Length > 0)
            ]);
        }
        var lines = Stack(4, title, summary);
        if (submitNotice != null && scope.OpenSubmit != null)
            lines.Children.Add(Columns("*,Auto", Wrap(submitNotice, Yellow),
                Tool(IconId.Close, T("关闭", "Dismiss"), () => { submitNotice = null; RenderHeading(); }, 13)));
        heading.Child = Pad(lines, 14, 9);
        heading.BorderThickness = new(0, 0, 0, 1);
        heading.BorderBrush = Rule;
    }

    async Task OpenSubmit(ReviewFile[] files)
    {
        if (openingSubmit || scope.OpenSubmit is not { } open) return;
        openingSubmit = true;
        submitNotice = null;
        UpdateRevert();
        RenderHeading();
        try
        {
            submitNotice = files.Length == 0 ? T("请在已打开文件中选择要提交的文件。", "Select opened files to submit.")
                : await open(files);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { submitNotice = L10n.Message(error); }
        finally
        {
            openingSubmit = false;
            if (!disposed)
            {
                UpdateRevert();
                RenderHeading();
            }
        }
    }

    internal void Update(ChangeSource next, ChangeScope current)
    {
        var checkedSubmit = next.P4SubmitMessage != null && source.P4SubmitMessage != next.P4SubmitMessage;
        source = next;
        if (checkedSubmit) submitNotice = null;
        if (ReferenceEquals(scope, current) && !scope.Empty)
        {
            if (checkedSubmit) RenderHeading();
            return;
        }
        scope = current;
        foreach (var doc in open.ToArray())
        {
            if (doc.Editing) continue;
            var prior = doc.File;
            var revised = scope.Find(prior.ID);
            if (revised == null && scope.Section(prior.ID.Version)?.Load != null)
            {
                if (!doc.Stale) doc.Invalidate();
                continue;
            }
            if (revised == null)
            {
                revised = scope.Replacement(prior.ID);
                if (revised == null) { Close(doc, false); continue; }
                if (open.FirstOrDefault(d => d.File.ID == revised.ID) is { } existing)
                {
                    existing.Keep |= doc.Keep;
                    if (active == doc) active = existing;
                    Close(doc, false);
                    continue;
                }
            }
            if (prior.ID != revised.ID || prior.Kind != revised.Kind || prior.Revisions != revised.Revisions)
                doc.Invalidate();
            doc.File = revised;
        }
        RenderTree();
        RenderDocuments();
        CheckFile();
    }

    void Fit()
    {
        bool reading = active != null;
        documents.IsVisible = splitter.IsVisible = reading;
        var files = body.ColumnDefinitions[0];
        files.MinWidth = reading ? 165 : 0;
        var preferred = Math.Clamp(body.Bounds.Width - 635, 181, 273);
        files.MaxWidth = reading ? Math.Max(165, body.Bounds.Width - 375) : double.PositiveInfinity;
        files.Width = reading ? new(Math.Clamp(Settings.GetDouble("review.files", preferred), 165, files.MaxWidth))
            : GridLength.Star;
        body.ColumnDefinitions[2].Width = reading ? GridLength.Star : new(0);
    }

    bool Closed(TreeRow row) => Folds.Contains(row.Key) ||
        row.Node == null && row.Section.Shelf && !scope.ShelfOnly && !shelfExpanded &&
        !(Filtering && row.Section.Load == null);

    async Task Toggle(TreeRow row)
    {
        bool closed = Closed(row);
        if (row.Node == null && row.Section.Shelf)
        {
            shelfExpanded = true;
            if (row.Section.Load != null)
            {
                Folds.Remove(row.Key);
                await row.Section.Load();
                return;
            }
        }
        if (closed) Folds.Remove(row.Key);
        else Folds.Add(row.Key);
        RenderTree(row.Key);
    }

    void RenderTree((ChangeLayer, string)? select = null, bool resetScroll = false)
    {
        var rows = new List<TreeRow>();
        visibleFiles.Clear();
        foreach (var section in scope.Sections)
        {
            var files = fileQuery.Apply(section.Files, f => f.SearchPath);
            if (files.Length == 0 && section.Load == null) continue;
            var parent = new TreeRow(section, Count: files.Length);
            rows.Add(parent);
            if (Closed(parent)) continue;
            foreach (var item in PathNode<ReviewFile>.Rows(files, f => f.TreePath,
                         path => Folds.Contains((section.ID, path)), treeMode))
            {
                var row = new TreeRow(section, item);
                rows.Add(row);
                if (row.File != null) visibleFiles.Add(row);
            }
        }
        var viewer = tree.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = resetScroll ? default : viewer?.Offset ?? default;
        tree.ItemsSource = rows;
        tree.SelectedItem = select != null ? rows.FirstOrDefault(r => r.Key == select) :
            rows.FirstOrDefault(r => r.File != null && r.File.ID == active?.File.ID);
        if (viewer != null) viewer.Offset = offset;
        UpdatePosition();
        UpdateRevert();
        status.IsVisible = rows.Count == 0;
        var empty = Filtering ? T("没有匹配的文件", "No matching files") : T("没有本地变更", "No local changes");
        status.Child = status.IsVisible ? Pad(Label(source.Status ?? empty, Dim), 14, 12) : null;
        status.VerticalAlignment = V.Top;
    }

    Control RenderRow(TreeRow row)
    {
        if (row.Node == null)
        {
            var section = row.Section;
            var icon = Closed(row) ? IconId.ChevronRight : IconId.ChevronDown;
            var info = section.Status ?? (section.Load != null
                ? Filtering ? T("展开筛选", "Expand to filter") : T("展开查看", "Expand")
                : Filtering ? $"{row.Count} / {section.Files.Length}" : row.Count.ToString());
            var count = Label(info, Dim, 12);
            var view = Columns("19,Auto,*", Icons.Create(icon, 13, Dim),
                Label(section.Title, Ink, 13, true), Pad(count, 9, 0));
            return Tip(Pad(view, 7, 6), section.Title + "   " + info);
        }
        if (row.File is not { } file)
            return WithFileMenu(row, FileTree.Folder(row.Node.Name, Closed(row), row.Node.Depth, row.Node.Path));
        var leaf = FileTree.Leaf(file.TreePath, file.Kind, row.Node.Depth, file.Module, file.Conflict,
            treeMode ? null : Path.GetDirectoryName(file.TreePath)?.Replace('\\', '/'));
        if (file.Stage == null || file.Conflict) return WithFileMenu(row, leaf);
        var stage = Tool(file.Staged ? IconId.Minus : IconId.Plus,
            file.Staged ? T("取消暂存", "Unstage") : T("暂存", "Stage"), file.Stage, 14);
        return Columns("*,26", leaf, stage);
    }

    Task Refresh() => RefreshPreview(source.Refresh);

    public void Dispose()
    {
        disposed = true;
        poll.Stop();
        foreach (var doc in open) doc.Dispose();
        open.Clear();
        active = null;
    }
}
