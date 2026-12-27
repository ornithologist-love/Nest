using System.Text;

namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    static string WorkText(Root root, string path)
    {
        var file = root.Resolve(path);
        if (!File.Exists(file)) return "";
        var info = new FileInfo(file);
        if (info.Length > 32 * 1024 * 1024) throw new IOException(T("文件过大，无法显示文本差异。", "Too large for a text comparison."));
        var bytes = File.ReadAllBytes(file);
        if (bytes.Contains((byte)0)) throw new IOException(Tr("diff.binary"));
        return new UTF8Encoding(false, true).GetString(bytes);
    }
    static (string Base, string Text) LocalTexts(Entry f)
    {
        var body = f.Change.IsDeleted() ? "" : WorkText(f.Root, f.Path);
        var original = f.Change.IsUntracked() || f.Root.State.Branch.Oid == null ? "" :
            f.Root.Repo.FileAtRevision("HEAD", f.Change.OrigPath ?? f.Path) ?? "";
        return (original, body);
    }
    async Task LocalDiff(Entry f)
    {
        if (f.Change.Conflict != null) { await Conflicts(f.Root, f.Path); return; }
        if (f.Change.IsSubmodule) { await ShowModuleChange(f, Side.Changelist); return; }
        if (IsUnrealAsset(f.Path))
        {
            await ShowAssetChange(f, Side.Changelist);
            return;
        }
        var (before, after) = await Task.Run(() => LocalTexts(f));
        if (partials.Get(f.Key) is { } selection && (selection.Base != before || selection.Text != after))
        {
            if (!await Forms.Confirm(host, Tr("commit.partial.stale"), Tr("commit.partial.stale.message", f.Path),
                T("清除旧选择", "Clear stale selection"))) return;
            partials.Remove([f.Key]);
            included.Remove(f.Key);
            RenderChanges();
            CommitState();
        }
        await OpenDiff(f.Root, f.Path, "local", "HEAD  " + ShortId(f.Root.State.Branch.Oid),
            Tr("diff.title.local"), before, after, f);
    }
    static (string Before, string After) ReadRevisionPair(Root root, string hash, string? parent, ChangedFile file)
    {
        var oldPath = file.OrigPath ?? file.Path;
        bool module = root.HasModule(file.Path) || root.HasModule(oldPath);
        string Read(string revision, string path)
        {
            if (module) return root.Repo.GitlinkAt(revision, path) ?? "";
            return root.Repo.FileAtRevision(revision, path) ?? "";
        }
        return (parent == null || file.Kind == ChangeKind.Added ? "" : Read(parent, oldPath),
            file.Kind == ChangeKind.Deleted ? "" : Read(hash, file.Path));
    }

    // Reserve a tab before starting I/O. A slower read must not steal focus or revive a closed tab.
    async Task LoadComparison(Root root, string key, string path, string title, Func<(string Before, string After)> read,
        Func<string, string, Control> render, string? revision = null, bool module = false)
    {
        if (disposed || root != Target) return;
        var id = key + ":" + path;
        var doc = FindDoc(root, id);
        if (doc != null)
        {
            SelectDocument(doc);
            if (doc.Loading || doc.Dirty || revision != null) return;
        }
        else
        {
            doc = new(root, id, title, Pad(Label(T("正在读取差异…", "Loading changes…"), Dim), 14, 12))
                { RevisionHash = revision, Module = module, IconPath = path };
            Put(doc);
        }

        doc.Loading = true;
        try
        {
            var (before, after) = await Task.Run(read);
            if (disposed || !openDocs.Contains(doc) || doc.Dirty) return;
            if (doc.Diff?.Matches(before, after) == true) return;
            var old = doc.View;
            doc.View = before.Contains('\0') || after.Contains('\0')
                ? Pad(Wrap(Tr("diff.binary"), Dim), 15, 12) : render(before, after);
            TrackEdits(doc);
            if (activeDoc == doc) SelectDocument(doc);
            else UpdateTabs();
            (old as IDisposable)?.Dispose();
            if (doc.Diff is { } diff) await diff.Compute();
        }
        catch
        {
            if (disposed || !openDocs.Contains(doc)) return;
            await CloseDocument(doc);
            throw;
        }
        finally { doc.Loading = false; }
    }

    Task CommitDiff(Root root, string hash, string? parent, ChangedFile file)
    {
        var oldTitle = parent == null ? Tr("diff.title.empty") : ShortId(parent);
        var newTitle = ShortId(hash);
        var module = root.HasModule(file.Path) || root.HasModule(file.OrigPath ?? file.Path);
        if (!module && IsUnrealAsset(file.Path))
            return ShowAsset(root, hash + ":" + file.Path, Path.GetFileName(file.Path) + " · " + newTitle,
                parent == null || file.Kind == ChangeKind.Added ? null : new(file.OrigPath ?? file.Path, parent, oldTitle),
                file.Kind == ChangeKind.Deleted ? null : new(file.Path, hash, newTitle), hash);
        return LoadComparison(root, hash, file.Path, Path.GetFileName(file.Path) + " · " + newTitle,
            () => ReadRevisionPair(root, hash, parent, file),
            (before, after) => module ? ModuleComparison(root, file.Path, before, after, oldTitle, newTitle)
                : new DiffView(file.Path, oldTitle, newTitle, before, after, null, null,
                    line => JumpFromDiff(root, file.Path, after, line),
                    copyPath: () => Task.FromResult(root.Resolve(file.Path))), hash, module);
    }

    async Task JumpFromDiff(Root root, string path, string text, int line)
    {
        if (!File.Exists(root.Resolve(path))) { Notice(T("文件已从工作区删除。", "The file was deleted from the working tree.")); return; }
        string current = FindDoc(root, root.Resolve(path))?.Code?.Text ?? await Task.Run(() => WorkText(root, path));
        if (text != current)
            line = DiffView.MapLine(await Task.Run(() => CoreApi.LineChanges(text, current)), line, true);
        await OpenFile(root, path, line);
    }

    async Task WorkingDiff(Root root, string revision, ChangedFile file)
    {
        if (IsUnrealAsset(file.Path))
        {
            await ShowAsset(root, "working:" + revision + ":" + file.Path, Path.GetFileName(file.Path) + " · " + ShortId(revision),
                file.Kind == ChangeKind.Added ? null : new(file.OrigPath ?? file.Path, revision, ShortId(revision)),
                File.Exists(root.Resolve(file.Path)) ? new(file.Path, null, Tr("diff.title.local")) : null);
            return;
        }
        var (before, after) = await Task.Run(() => (root.Repo.FileAtRevision(revision, file.OrigPath ?? file.Path),
            WorkText(root, file.Path)));
        await OpenDiff(root, file.Path, "working:" + revision, revision, Tr("diff.title.local"), before ?? "", after,
            working: WorkingFile.Open(root.Resolve(file.Path)));
    }
    async Task OpenDiff(Root root, string path, string id, string oldTitle, string newTitle,
        string original, string text, Entry? local = null, WorkingFile? working = null)
    {
        if (text.Contains('\0') || original.Contains('\0'))
        {
            Notice(Tr("diff.binary"), true);
            return;
        }
        var diff = new DiffView(path, oldTitle, newTitle, original, text, local == null ? null : partials.Get(local.Key)?.Copy(),
            local == null ? null : selection =>
            {
                if (!entries.Any(e => e.Key == local.Key)) return;
                included.Add(local.Key);
                partials.Update(local.Key, selection);
            }, line => JumpFromDiff(root, path, text, line), copyPath: () => Task.FromResult(root.Resolve(path)),
            workingFile: working);
        var doc = new Document(root, id + ":" + path, Path.GetFileName(path), diff);
        TrackEdits(doc);
        Put(doc);
        if (!openDocs.Contains(doc)) return;
        await diff.Compute();
    }
}

internal sealed partial class DiffView : Grid, IDisposable
{
    readonly CodeView old, next, unified;
    readonly Grid split;
    internal double? SplitBoundary => Unified || !split.IsLoaded ? null : old.Bounds.Width + connector.Bounds.Width / 2;
    readonly Border body = new();
    readonly TextBlock counter = Label("", Dim, 12);
    readonly ComboBox spaces;
    readonly CheckBox chunk;
    readonly Connector connector;
    readonly string original;
    string current;
    public bool Matches(string before, string after) => original == before && current == after;
    readonly LineSelectionStore.Selection selection;
    readonly Action<LineSelectionStore.Selection>? changed;
    readonly Func<int, Task>? jump;
    UnifiedModel model = UnifiedModel.Empty;
    DiffBlock[] blocks = [];
    int index = -1, computation;
    internal sealed record Position(double Top, int Block, int[] Expanded, bool Single);
    Position? restore;
    bool syncing, disposed, transferring;
    bool CanSelect => changed != null && spaces.SelectedIndex == 0;
    public CodeView Focused { get; private set; }

    public DiffView(string path, string before, string after, string original, string current,
        LineSelectionStore.Selection? prior, Action<LineSelectionStore.Selection>? changed, Func<int,Task>? jump,
        StagingActions? stage = null, bool embedded = false, Func<Task<string>>? copyPath = null,
        WorkingFile? workingFile = null, bool allowRestoreBlock = false)
    {
        restoreBlock = allowRestoreBlock && workingFile != null;
        this.stage = stage;
        this.original = original;
        this.current = current;
        this.changed = changed;
        this.jump = jump;
        selection = prior ?? new(original, current);
        old = new(path, original) { Tint = true };
        next = new(path, current, editable: workingFile != null) { Tint = true };
        unified = new(path, "") { Tint = true };
        Focused = next;
        connector = new(this);
        old.Editor.TextArea.TextView.VisualLinesChanged += (_, _) => connector.InvalidateVisual();
        next.Editor.TextArea.TextView.VisualLinesChanged += (_, _) => connector.InvalidateVisual();
        split = Columns("*,32,*", old, connector, next);
        autoButton = LayoutButton(T("自动", "Auto"), null);
        singleButton = LayoutButton(T("单栏", "Unified"), true);
        doubleButton = LayoutButton(T("双栏", "Split"), false);
        foldButton = Flat("", ToggleContext);
        Tip(foldButton, T("折叠未改动内容，保留上下各三行", "Fold unchanged lines with three lines of context"));
        singleHeading = Line(20, Label("−  " + before, Dim, 12), Label("+  " + after, Dim, 12));
        singleHeading.IsVisible = false;
        var titles = Columns("*,*", Label(before, Dim, 12), Label(after, Dim, 12));
        splitHeading = titles;
        split.ColumnDefinitions[0].MinWidth = split.ColumnDefinitions[2].MinWidth = 136;
        var handle = Divider(width: changed == null && !restoreBlock ? 12 : 6);
        handle.HorizontalAlignment = changed == null && !restoreBlock ? H.Center : H.Left;
        handle.Background = Brushes.Transparent;
        SetColumn(handle, 1);
        split.Children.Add(handle);
        old.SizeChanged += (_, _) =>
        {
            if (SplitBoundary is { } center) titles.ColumnDefinitions[0].Width = new(Math.Max(0, center - 13));
        };
        FitLayout();
        spaces = Combo(new[] { Tr("diff.whitespace.compare"), Tr("diff.whitespace.trim"), Tr("diff.whitespace.ignore") });
        chunk = Check(T("包含当前块", "Include block"));
        chunk.Click += (_, _) => ToggleBlock(index);
        Tip(chunk, Tr("diff.include.tooltip"));
        var tools = Line(5, Tool(IconId.ArrowUp, Tr("diff.previous"), () => Move(-1)),
            Tool(IconId.ArrowDown, Tr("diff.next"), () => Move(1)), counter,
            Line(0, autoButton, singleButton, doubleButton), foldButton, spaces);
        var fileTools = Line(5);
        TextBlock? copyLabel = null;
        if (copyPath != null)
        {
            var hint = T("复制路径和 Diff", "Copy path and diff");
            copyLabel = Label(hint, Ink, 12);
            var copy = CopyButton(hint, async () =>
            {
                // Snapshot the right buffer at click time, including unsaved edits.
                var text = next.Text;
                var absolute = await copyPath();
                var patch = await Task.Run(() => CoreApi.UnifiedPatch(path.Replace('\\', '/'), original, text));
                return absolute + "\n\n" + (patch.Length > 0 ? patch : Tr("diff.identical"));
            }, copyLabel);
            fileTools.Children.Add(copy);
        }
        if (restoreBlock)
        {
            restoreCurrent = Tool(IconId.Rollback, T("还原当前差异块", "Revert current change"),
                () => RestoreBlockAsync(index));
            fileTools.Children.Add(restoreCurrent);
        }
        if (workingFile != null) AttachEditor(workingFile, fileTools);
        if (jump != null) tools.Children.Add(Tool(IconId.Edit, Tr("diff.jumpToSource"), Jump));
        tools.Children.Add(chunk);
        StageControls(tools);
        var headings = new Grid { Children = { splitHeading, singleHeading } };
        if (!embedded)
        {
            // Keep file actions reachable when staging tools overflow the available width.
            var toolbar = Columns("*,Auto", Scroll(tools, true), fileTools);
            toolbar.HorizontalAlignment = H.Left;
            Children.Add(Rows("Auto,Auto,*", Bar(toolbar), Pad(headings, 13, 5, Hover), body));
        }
        else Children.Add(fileTools.Children.Count == 0 ? body : Rows("Auto,*", Bar(fileTools), body));
        SizeChanged += (_, _) =>
        {
            if (layout == null) FitLayout();
            var compact = !embedded && Bounds.Width < 660;
            if (compact == compactActions) return;
            compactActions = compact;
            if (copyLabel != null) copyLabel.IsVisible = !compact;
            UpdateSave();
        };
        spaces.SelectionChanged += (_, _) => { if (!transferring) _ = Guard(Compute); };
        old.Scrolled += () => SyncScroll(old, next, true);
        next.Scrolled += () => SyncScroll(next, old, false);
        old.ClickLine = i => ToggleLine(i, true);
        next.ClickLine = i => ToggleLine(i, false);
        unified.ClickLine = i =>
        {
            if (i < 0 || i >= model.Rows.Count) return;
            var row = model.Rows[i];
            if (row.Kind == UnifiedModel.RowKind.Deleted && row.Old != null) ToggleLine(row.Old.Value, true);
            else if (row.New != null) ToggleLine(row.New.Value, false);
        };
        unified.Number = line =>
        {
            if (line >= model.Rows.Count) return "";
            var row = model.Rows[line];
            char sign = row.Kind switch
            {
                UnifiedModel.RowKind.Added => '+',
                UnifiedModel.RowKind.Deleted => '−',
                _ => ' ',
            };
            return $"{row.Old + 1,5} {row.New + 1,5} {sign}";
        };
        foreach (var c in new[] { old, next, unified })
        {
            c.NavigateMark = line =>
            {
                int target = BlockAtOrBefore(line, c == old, c == unified);
                if (target >= 0) Reveal(target);
            };
            c.GotFocus += (_, _) => { Focused = c; UpdateFragment(); };
            c.Editor.TextArea.Caret.PositionChanged += (_, _) =>
            {
                if (syncing || !c.IsKeyboardFocusWithin || blocks.Length == 0) return;
                int line = c.CurrentLine;
                int i = BlockAtOrBefore(line, c == old, Unified);
                if (i >= 0 && i != index)
                {
                    index = i;
                    connector.InvalidateVisual();
                    Count();
                }
            };
        }
    }
    public Task Compute() => Compute(CancellationToken.None);

    internal async Task Compute(CancellationToken token, bool editing = false)
    {
        int id = ++computation;
        if (editing)
        {
            await Task.Delay(200, token);
            if (disposed || id != computation) return;
        }
        var snapshot = Working == null ? current : next.Text;
        var whitespace = (WhitespaceMode)spaces.SelectedIndex;
        var result = await Task.Run(() =>
        {
            var diffs = CoreApi.DiffTexts(original, snapshot, whitespace);
            token.ThrowIfCancellationRequested();
            var rows = UnifiedModel.Build(original, snapshot, diffs);
            return (diffs, rows, ContextFold.Build(rows));
        }, token);
        token.ThrowIfCancellationRequested();
        if (disposed || computation != id) return;
        recalculating = false;
        var previous = folds;
        (blocks, model, folds) = result;
        if (editing)
        {
            RefreshEditedLines(previous, snapshot);
            return;
        }
        if (expanded.Count != 0) expanded.IntersectWith(folds.Select(f => f.Old));
        unified.ClearFoldings();
        index = blocks.Length > 0 ? 0 : -1;
        Display(decorate: true);
    }

    void Display(bool decorate = false)
    {
        if (Unified && unified.Text != model.Text) unified.Text = model.Text;
        body.Child = Unified ? unified : split;
        Focused = Unified ? unified : next;
        ApplyFolds();
        if (decorate) Decorate();
        else
        {
            if (Unified) unified.Redraw();
            Count();
        }
        if (IsLoaded) Dispatcher.UIThread.Post(Locate, DispatcherPriority.Loaded);
        else Loaded += AfterLayout;

        void AfterLayout(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            Loaded -= AfterLayout;
            Dispatcher.UIThread.Post(Locate, DispatcherPriority.Loaded);
        }
        void Locate()
        {
            if (disposed) return;
            if (restore is not { } position)
            {
                if (index >= 0) Reveal(index);
                return;
            }
            restore = null;
            index = blocks.Length == 0 ? -1 : Math.Clamp(position.Block, 0, blocks.Length - 1);
            // AvaloniaEdit brings the new editor's caret into view on first layout.
            // Place it in the previous viewport before restoring its precise offset.
            var pane = Unified ? unified : next;
            var top = PositionForLayout(position);
            var middle = (int)pane.DocumentLineAt(pane.VisualTop(top) + pane.Viewport / 2);
            if (!Unified) old.Reveal(MapLine(middle, false));
            pane.Reveal(middle);
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && pane.IsLoaded) pane.ScrollLine(top);
            }, DispatcherPriority.Background);
            Count();
        }
    }
    void Decorate()
    {
        foreach (var pane in new[] { old, next, unified })
        {
            pane.Checkable = CanSelect;
            pane.Marks.Clear();
            pane.Words.Clear();
        }
        foreach (var b in blocks)
        {
            var c = b.Change;
            for (uint i = c.BaseStart; i < c.BaseStart + c.BaseCount; i++)
                old.Marks[(int)i] = new(c.Kind, CanSelect && selection.ExcludedBaseLines.Contains(i));
            for (uint i = c.Start; i < c.Start + c.Count; i++)
                next.Marks[(int)i] = new(c.Kind, CanSelect && selection.ExcludedLines.Contains(i));
            old.Words.AddRange(b.BaseInline);
            next.Words.AddRange(b.Inline);
        }
        unified.Words.AddRange(model.Words);
        for (int i = 0; i < model.Rows.Count; i++)
        {
            var row = model.Rows[i];
            if (row.Kind == UnifiedModel.RowKind.Added && row.New is int n) unified.Marks[i] = new(LineChangeKind.Added, next.Marks[n].Excluded);
            if (row.Kind == UnifiedModel.RowKind.Deleted && row.Old is int o) unified.Marks[i] = new(LineChangeKind.Deleted, old.Marks[o].Excluded);
        }
        old.Redraw();
        next.Redraw();
        unified.Redraw();
        connector.InvalidateVisual();
        Count();
    }
    void Count()
    {
        counter.Text = index < 0 ? Tr("diff.identical") : $"{index + 1} / {blocks.Length}";
        UpdateFragment();
        chunk.IsVisible = CanSelect && index >= 0;
        if (restoreCurrent != null) restoreCurrent.IsEnabled = CanRestoreBlock && index >= 0;
        if (chunk.IsVisible) chunk.IsChecked = Included(index);
    }
    bool? Included(int i)
    {
        var c = blocks[i].Change;
        int excluded = 0;
        for (var k = c.Start; k < c.Start + c.Count; k++) if (selection.ExcludedLines.Contains(k)) excluded++;
        for (var k = c.BaseStart; k < c.BaseStart + c.BaseCount; k++) if (selection.ExcludedBaseLines.Contains(k)) excluded++;
        return excluded == 0 ? true : excluded == c.Count + c.BaseCount ? false : null;
    }
    public void IncludeAll()
    {
        selection.ExcludedBaseLines.Clear();
        selection.ExcludedLines.Clear();
        Decorate();
    }
    void ToggleLine(int line, bool fromBase)
    {
        if (!CanSelect || !(fromBase ? old : next).Marks.ContainsKey(line)) return;
        var set = fromBase ? selection.ExcludedBaseLines : selection.ExcludedLines;
        if (!set.Remove((uint)line)) set.Add((uint)line);
        changed!(selection);
        Decorate();
    }
    void ToggleBlock(int i)
    {
        if (i < 0 || !CanSelect) return;
        index = i;
        var c = blocks[i].Change;
        bool include = Included(i) != true;
        void Set(HashSet<uint> set, uint start, uint count)
        {
            for (uint line = start; line < start + count; line++)
                if (include) set.Remove(line); else set.Add(line);
        }
        Set(selection.ExcludedBaseLines, c.BaseStart, c.BaseCount);
        Set(selection.ExcludedLines, c.Start, c.Count);
        changed!(selection);
        Decorate();
    }

    internal double FirstLine => Unified ? unified.FirstLine : next.FirstLine;
    internal void KeepPosition(DiffView prior)
    {
        RestorePosition(prior.SavePosition());
        foldContext = prior.foldContext;
        layout = prior.layout;
        transferring = true;
        try { spaces.SelectedIndex = prior.spaces.SelectedIndex; }
        finally { transferring = false; }
        FitLayout();
    }

    public void Move(int delta)
    {
        if (blocks.Length > 0) Reveal((index + delta + blocks.Length) % blocks.Length);
    }
    void Reveal(int pos)
    {
        index = pos;
        syncing = true;
        try
        {
            var c = blocks[pos].Change;
            if (Unified) unified.Reveal(model.BlockRows[pos]);
            else { old.Reveal((int)c.BaseStart); next.Reveal((int)c.Start); }
        }
        finally { syncing = false; }
        Count();
        connector.InvalidateVisual();
    }
    public Task Jump()
    {
        int line = Focused.CurrentLine;
        if (Unified)
        {
            int j = Math.Min(line, model.Rows.Count - 1);
            while (j >= 0 && model.Rows[j].New == null) j--;
            line = j < 0 ? 0 : model.Rows[j].New!.Value;
        }
        else if (Focused == old) line = MapLine(line, true);
        return jump?.Invoke(line) ?? Task.CompletedTask;
    }
    int BlockAtOrBefore(int line, bool fromBase, bool single = false)
    {
        int low = 0, high = blocks.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            var c = blocks[mid].Change;
            int start = single ? model.BlockRows[mid] : (int)(fromBase ? c.BaseStart : c.Start);
            if (start <= line) low = mid + 1;
            else high = mid;
        }
        return low - 1;
    }

    int MapLine(int line, bool fromBase)
    {
        int block = BlockAtOrBefore(line, fromBase);
        return block < 0 ? line : MapLine(blocks[block].Change, line, fromBase);
    }

    public static int MapLine(IEnumerable<LineChange> changes, int line, bool fromBase) =>
        changes.LastOrDefault(c => (fromBase ? c.BaseStart : c.Start) <= line) is { } change
            ? MapLine(change, line, fromBase) : line;

    static int MapLine(LineChange change, int line, bool fromBase)
    {
        var (start, count, target, targetCount) = fromBase
            ? ((int)change.BaseStart, (int)change.BaseCount, (int)change.Start, (int)change.Count)
            : ((int)change.Start, (int)change.Count, (int)change.BaseStart, (int)change.BaseCount);
        if (line < start + count) return target + Math.Min(line - start, Math.Max(0, targetCount - 1));
        return Math.Max(0, line + target + targetCount - start - count);
    }
    void SyncScroll(CodeView from, CodeView to, bool fromBase)
    {
        connector.InvalidateVisual();
        if (syncing || Unified || disposed) return;
        syncing = true;
        try
        {
            var first = from.FirstLine;
            var line = MapLine((int)first, fromBase);
            to.ScrollLine(line + first - (int)first);
        }
        finally { syncing = false; }
    }
    public void Dispose()
    {
        disposed = true;
        old.Dispose();
        next.Dispose();
        unified.Dispose();
    }

    sealed class Connector : Control
    {
        readonly DiffView diff;
        readonly List<(int Index, Rect Area)> hits = [];
        internal Connector(DiffView view)
        {
            diff = view;
            ClipToBounds = true;
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                foreach (var (index, area) in hits)
                {
                    if (!area.Contains(e.GetPosition(this))) continue;
                    if (diff.restoreBlock) _ = Guard(() => diff.RestoreBlockAsync(index), TopLevel.GetTopLevel(diff) as Window);
                    else diff.ToggleBlock(index);
                    e.Handled = true;
                    break;
                }
            };
            if (view.changed != null) Tip(this, Tr("diff.include.tooltip"));
            else if (view.restoreBlock) Tip(this, T("还原这一段到左侧版本", "Revert this change to the left revision"));
        }
        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(Chrome, new Rect(Bounds.Size));
            hits.Clear();
            double w = Bounds.Width, h = Bounds.Height;
            if (w <= 0 || h <= 0) return;
            int first = Math.Min(diff.BlockAtOrBefore((int)diff.old.FirstLine, true),
                diff.BlockAtOrBefore((int)diff.next.FirstLine, false));
            for (int i = Math.Max(first, 0); i < diff.blocks.Length; i++)
            {
                var c = diff.blocks[i].Change;
                var a = diff.old.VisualTop(c.BaseStart) - diff.old.Offset;
                var b = a + Math.Max(1, c.BaseCount * diff.old.LineHeight);
                var x = diff.next.VisualTop(c.Start) - diff.next.Offset;
                var y = x + Math.Max(1, c.Count * diff.next.LineHeight);
                if (Math.Max(b, y) < 0) continue;
                if (Math.Min(a, x) > h) break;
                DiffColors.Ribbon(ctx, w, a, b, x, y, DiffColors.Block(c.Kind, Dark),
                    DiffColors.Marker(c.Kind, Dark), i == diff.index);
                if (!diff.CanSelect && !diff.CanRestoreBlock) continue;
                double cy = Math.Clamp((a + x) / 2 + 9, 8, Math.Max(8, h - 8));
                if (diff.CanRestoreBlock)
                {
                    var rect = new Rect(w / 2 - 9, cy - 9, 18, 18);
                    hits.Add((i, rect));
                    ctx.DrawRectangle(Base, new Pen(Dim, .8), rect, 4, 4);
                    var arrow = new Pen(Ink, 1.6);
                    ctx.DrawLine(arrow, new(w / 2 - 5, cy), new(w / 2 + 5, cy));
                    ctx.DrawLine(arrow, new(w / 2 + 1, cy - 4), new(w / 2 + 5, cy));
                    ctx.DrawLine(arrow, new(w / 2 + 1, cy + 4), new(w / 2 + 5, cy));
                    continue;
                }
                var box = new Rect(w / 2 - 7, cy - 7, 14, 14);
                var value = diff.Included(i);
                hits.Add((i, box));
                ctx.DrawRectangle(value == false ? Base : new SolidColorBrush(DiffColors.Accent), new Pen(Dim, .8), box);
                var pen = new Pen(OnAccent, 1.5);
                if (value == null) ctx.DrawLine(pen, new(w / 2 - 4, cy), new(w / 2 + 4, cy));
                else if (value == true)
                {
                    ctx.DrawLine(pen, new(w / 2 - 4, cy), new(w / 2 - 1, cy + 3));
                    ctx.DrawLine(pen, new(w / 2 - 1, cy + 3), new(w / 2 + 4, cy - 3));
                }
            }
        }
    }
}
