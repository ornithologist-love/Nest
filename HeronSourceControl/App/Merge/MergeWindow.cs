using AvaloniaEdit.Document;

namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    async Task Conflicts(Root root, string? selected = null)
    {
        if (Busy) return;
        var (state, labels) = await Task.Run(() => (root.Repo.Status(), root.Repo.ConflictLabels()));
        var conflicts = state.Changes.Where(c => c.Conflict.HasValue).ToArray();
        if (conflicts.Length == 0) { Notice(Tr("merge.allResolved")); return; }
        var win = Forms.Dialog(Tr("conflicts.title"), 760, 485);
        var list = List<FileChange>(c => Pad(Columns("*,190", FileRow(c.Path, Red), Label(c.Conflict!.Value.Title(), Dim, 12)), 6, 4), true);
        list.ItemsSource = conflicts;
        list.SelectedItem = conflicts.FirstOrDefault(c => c.Path == selected) ?? conflicts[0];
        void RefreshConflicts()
        {
            var left = root.State.Changes.Where(c => c.Conflict != null).ToArray();
            if (left.Length == 0) { win.Close(); return; }
            list.ItemsSource = left;
            list.SelectedIndex = 0;
        }
        async Task Accept(ConflictSide side)
        {
            var files = list.SelectedItems!.OfType<FileChange>().ToArray();
            string title = Tr(side == ConflictSide.Ours ? "conflicts.acceptOurs" : "conflicts.acceptTheirs");
            if (files.Length == 0 || !await Forms.Confirm(win, title, string.Join("\n", files.Select(c => c.Path)))) return;
            await Change(root, title, repo =>
            {
                foreach (var f in files)
                {
                    root.Resolve(f.Path);
                    repo.AcceptConflictSide(f.Path, side);
                }
            });
            RefreshConflicts();
        }
        async Task Merge(FileChange change)
        {
            if (IsDirty(root.Key(change.Path))) { await Forms.Alert(win, Tr("conflicts.title"), T("请先保存或关闭该文件。", "Save or close the file first.")); return; }
            var full = root.Resolve(change.Path);
            var stamp = File.GetLastWriteTimeUtc(full);
            var versions = await Task.Run(() => root.Repo.ConflictVersions(change.Path));
            if (new[] { versions.Base, versions.Ours, versions.Theirs }.Any(s => s?.Contains('\0') == true))
            {
                await Forms.Alert(win, Tr("conflicts.title"), Tr("diff.binary"));
                return;
            }
            var chunks = await Task.Run(() => CoreApi.MergeChunks(versions.Base ?? "", versions.Ours ?? "", versions.Theirs ?? ""));
            var editor = new MergeWindow(change.Path, versions, labels, chunks);
            if (await editor.ShowDialog<MergeWindow.Resolution?>(win) is not { } result) return;
            await Change(root, Tr("merge.apply"), repo =>
            {
                if (stamp != File.GetLastWriteTimeUtc(full) || versions != repo.ConflictVersions(change.Path))
                    throw new IOException(T("冲突文件已经变化，请重新合并。", "Conflict changed. Reopen the merge editor."));
                if (result.Side != null) repo.AcceptConflictSide(change.Path, result.Side.Value);
                else repo.ResolveConflict(change.Path, result.Text);
            });
            RefreshConflicts();
        }
        UI.Activate<FileChange>(list, Merge);
        var buttons = Line(6, Btn(Tr("conflicts.acceptOurs"), () => Accept(ConflictSide.Ours)),
            Btn(Tr("conflicts.acceptTheirs"), () => Accept(ConflictSide.Theirs)),
            Btn(Tr("conflicts.merge"), () => list.SelectedItem is FileChange item ? Merge(item) : Task.CompletedTask, true),
            Btn(Tr("conflicts.close"), win.Close));
        buttons.HorizontalAlignment = H.Right;
        win.Content = Pad(Rows("42,*,50", Label($"{root.Name}     {labels.Ours}    ↔    {labels.Theirs}", Ink, 14, true), list, buttons), 14, 8);
        await win.ShowDialog(host);
    }
}

internal sealed class MergeWindow : Window
{
    internal sealed record Resolution(ConflictSide? Side, string? Text);

    sealed class Part(MergeChunk chunk, string left, string right, string basis)
    {
        public MergeChunk Chunk = chunk;
        public string Left = left, Right = right, BaseText = basis;
        public TextAnchor Start = null!, End = null!;
        public bool AppliedLeft, AppliedRight, IgnoreLeft, IgnoreRight;
        public int ResultLines => Start.Offset == End.Offset ? 0 : End.Line - Start.Line + (End.Column > 1 ? 1 : 0);
        public bool OpenLeft => Chunk.Kind != MergeChunkKind.Theirs && !AppliedLeft && !IgnoreLeft;
        public bool OpenRight => Chunk.Kind != MergeChunkKind.Ours && !AppliedRight && !IgnoreRight;
        public bool Pending => Chunk.Kind == MergeChunkKind.Both ? OpenLeft && OpenRight : OpenLeft || OpenRight;
    }
    readonly Part[] parts;
    readonly CodeView ours, result, theirs;
    readonly MergeLane leftLane, rightLane;
    readonly TextBlock count = Label("", Dim);
    readonly Button acceptLeft, acceptRight, skipLeft, skipRight;
    bool changing, syncing, confirmed, asking;
    int index;

    public MergeWindow(string path, ConflictVersions versions, ConflictLabels labels, MergeChunk[] chunks)
    {
        Title = Tr("merge.window.title", path);
        Width = 1320;
        Height = 820;
        MinWidth = 850;
        MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Chrome;
        Foreground = Ink;
        ours = new(path, versions.Ours ?? "") { Tint = true };
        result = new(path, versions.Base ?? "", true) { Tint = true };
        theirs = new(path, versions.Theirs ?? "") { Tint = true };
        parts = chunks.Select(c => new Part(c, Slice(ours, c.OursStart, c.OursCount),
            Slice(theirs, c.TheirsStart, c.TheirsCount), Slice(result, c.BaseStart, c.BaseCount))).ToArray();
        foreach (var p in parts)
        {
            var c = p.Chunk;
            Anchors(p, Offset(result, c.BaseStart), Offset(result, c.BaseStart + c.BaseCount));
        }
        index = Array.FindIndex(parts, p => p.Chunk.Kind == MergeChunkKind.Conflict);
        if (index < 0 && parts.Length != 0) index = 0;
        var toolbar = Line(6, Btn(Tr("merge.applyNonConflicting"), AutoMerge),
            Tool(IconId.ArrowUp, Tr("merge.previousConflict"), () => Move(-1)),
            Tool(IconId.ArrowDown, Tr("merge.nextConflict"), () => Move(1)),
            Tool(IconId.Rollback, Tr("menu.edit.undo"), () => result.Editor.Undo()),
            Btn(Tr("menu.edit.redo"), () => result.Editor.Redo()));
        acceptLeft = Btn(T("接受左侧  →", "Accept left  →"), () => Apply(index, true));
        acceptRight = Btn(T("←  接受右侧", "←  Accept right"), () => Apply(index, false));
        skipLeft = Btn(T("忽略左侧", "Ignore left"), () => Ignore(true));
        skipRight = Btn(T("忽略右侧", "Ignore right"), () => Ignore(false));
        var headings = Columns("*,*,*", Label(labels.Ours, Jade, 13, true), Label(Tr("merge.title.result"), Ink, 13, true),
            Label(labels.Theirs, Green, 13, true));
        leftLane = new(this, true);
        rightLane = new(this, false);
        var body = Columns("*,Auto,*,Auto,*", Columns("*,40", ours, leftLane), Divider(true, 3),
            result, Divider(true, 3), Columns("40,*", rightLane, theirs));
        var controls = Line(6, skipLeft, acceptLeft, acceptRight, skipRight);
        controls.HorizontalAlignment = H.Center;
        var actions = Line(6, Btn(Tr("merge.acceptSide", labels.Ours), () => Finish(ConflictSide.Ours)),
            Btn(Tr("merge.acceptSide", labels.Theirs), () => Finish(ConflictSide.Theirs)), Btn(Tr("common.cancel"), Close),
            Btn(Tr("merge.apply"), () => Finish(null), true));
        actions.HorizontalAlignment = H.Right;
        Content = Pad(Rows("43,32,*,42,45", Columns("*,Auto", toolbar, count), headings, body, controls, actions), 12, 6);
        ours.ClickLine = line => SelectAt(ours, line, true);
        theirs.ClickLine = line => SelectAt(theirs, line, false);
        foreach (var code in new[] { ours, result, theirs }) code.Scrolled += () => Synchronize(code);
        result.Editor.TextChanged += (_, _) => { if (!changing) Reconcile(); };
        Closing += async (_, e) =>
        {
            if (confirmed || result.Text == (versions.Base ?? "")) return;
            e.Cancel = true;
            if (asking) return;
            asking = true;
            if (await Forms.Confirm(this, Tr("merge.discard.title"), Tr("merge.discard.message"), Tr("merge.discard.confirm")))
            {
                confirmed = true;
                Close();
            }
            asking = false;
        };
        Closed += (_, _) => { ours.Dispose(); result.Dispose(); theirs.Dispose(); };
        Opened += (_, _) => { Refresh(); Locate(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            if (e.Key == Key.F7) Move(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        };
    }

    static int Offset(CodeView code, uint line) => line >= code.Editor.LineCount ? code.Editor.Document.TextLength
        : code.Editor.Document.GetLineByNumber((int)line + 1).Offset;
    static string Slice(CodeView code, uint start, uint length)
    {
        int offset = Offset(code, start);
        return code.Editor.Document.GetText(offset, Offset(code, start + length) - offset);
    }
    void Anchors(Part p, int start, int end)
    {
        p.Start = result.Editor.Document.CreateAnchor(start);
        p.End = result.Editor.Document.CreateAnchor(end);
        p.Start.SurviveDeletion = p.End.SurviveDeletion = true;
        p.Start.MovementType = AnchorMovementType.BeforeInsertion;
        p.End.MovementType = AnchorMovementType.AfterInsertion;
    }
    void Apply(int i, bool left, bool update = true)
    {
        if (i < 0) return;
        var p = parts[i];
        if (!p.Pending || !(left ? p.OpenLeft : p.OpenRight)) return;
        bool append = left ? p.AppliedRight : p.AppliedLeft;
        var replacement = left ? p.Left : p.Right;
        int start = p.Start.Offset, end = p.End.Offset;
        if (append && replacement.Length > 0 && end > 0 && result.Editor.Document.GetCharAt(end - 1) != '\n')
            replacement = "\n" + replacement;
        changing = true;
        try
        {
            result.Editor.Document.Replace(append ? end : start, append ? 0 : Math.Max(0, end - start), replacement);
            Anchors(p, start, (append ? end : start) + replacement.Length);
        }
        finally { changing = false; }
        if (left) p.AppliedLeft = true; else p.AppliedRight = true;
        if (update) Refresh();
    }
    void Ignore(bool left)
    {
        if (index < 0) return;
        if (left) parts[index].IgnoreLeft = true; else parts[index].IgnoreRight = true;
        Refresh();
    }
    void AutoMerge()
    {
        using (result.Editor.Document.RunUpdate())
            for (int i = 0; i < parts.Length; i++)
                if (parts[i].Chunk.Kind != MergeChunkKind.Conflict) Apply(i, parts[i].Chunk.Kind != MergeChunkKind.Theirs, false);
        Refresh();
        Locate();
    }
    void Reconcile()
    {
        foreach (var p in parts)
        {
            string now = result.Editor.Document.GetText(p.Start.Offset, Math.Max(0, p.End.Offset - p.Start.Offset));
            if (now == p.BaseText) p.AppliedLeft = p.AppliedRight = false;
            else if (now == p.Left && p.Chunk.Kind != MergeChunkKind.Theirs)
                (p.AppliedLeft, p.AppliedRight) = (true, false);
            else if (now == p.Right && p.Chunk.Kind != MergeChunkKind.Ours)
                (p.AppliedLeft, p.AppliedRight) = (false, true);
            else if (p.Chunk.Kind == MergeChunkKind.Conflict && (now == p.Left + p.Right || now == p.Right + p.Left))
                p.AppliedLeft = p.AppliedRight = true;
        }
        Refresh();
    }

    void Refresh()
    {
        foreach (var c in new[] { ours, result, theirs }) c.Marks.Clear();
        void Mark(CodeView code, int start, int lines, bool conflict, bool resolved)
        {
            for (int line = start; line < start + Math.Max(1, lines); line++)
                code.Marks[Math.Min(line, code.Editor.LineCount - 1)] = new(resolved ? LineChangeKind.Added : LineChangeKind.Modified, false, conflict && !resolved);
        }
        foreach (var p in parts)
        {
            var c = p.Chunk;
            bool conflict = c.Kind == MergeChunkKind.Conflict;
            if (c.Kind != MergeChunkKind.Theirs) Mark(ours, (int)c.OursStart, (int)c.OursCount, conflict, !p.Pending);
            if (c.Kind != MergeChunkKind.Ours) Mark(theirs, (int)c.TheirsStart, (int)c.TheirsCount, conflict, !p.Pending);
            Mark(result, p.Start.Line - 1, p.ResultLines, conflict, !p.Pending);
        }
        leftLane.InvalidateVisual();
        rightLane.InvalidateVisual();
        ours.Redraw();
        result.Redraw();
        theirs.Redraw();
        var active = index < 0 ? null : parts[index];
        acceptLeft.IsEnabled = skipLeft.IsEnabled = active is { Pending: true, OpenLeft: true };
        acceptRight.IsEnabled = skipRight.IsEnabled = active is { Pending: true, OpenRight: true };
        int n = parts.Count(p => p.Pending);
        count.Text = $"{index + 1} / {parts.Length}     " + (n == 0 ? Tr("merge.allResolved") : T($"剩余 {n} 块", $"{n} unresolved"));
    }
    void Move(int delta)
    {
        if (index < 0) return;
        bool pending = parts.Any(p => p.Pending);
        for (int i = 0; i < parts.Length; i++)
        {
            index = (index + parts.Length + delta) % parts.Length;
            if (!pending || parts[index].Pending) break;
        }
        Locate();
        Refresh();
    }
    void SelectAt(CodeView code, int line, bool left)
    {
        int found = Array.FindIndex(parts, p =>
        {
            var (start, n) = left ? (p.Chunk.OursStart, p.Chunk.OursCount) : (p.Chunk.TheirsStart, p.Chunk.TheirsCount);
            return line >= start && line < start + Math.Max(1, n);
        });
        if (found < 0) { code.Reveal(line); return; }
        index = found;
        Locate();
        Refresh();
    }
    void Locate()
    {
        if (index < 0) return;
        var p = parts[index];
        syncing = true;
        try
        {
            ours.Reveal((int)p.Chunk.OursStart);
            result.Reveal(p.Start.Line - 1);
            theirs.Reveal((int)p.Chunk.TheirsStart);
        }
        finally { syncing = false; }
    }
    void Synchronize(CodeView source)
    {
        leftLane.InvalidateVisual();
        rightLane.InvalidateVisual();
        if (syncing || parts.Length == 0) return;
        syncing = true;
        try
        {
            static int At(Part p, CodeView pane, CodeView left, CodeView middle) =>
                pane == left ? (int)p.Chunk.OursStart : pane == middle ? p.Start.Line - 1 : (int)p.Chunk.TheirsStart;
            var anchor = parts.LastOrDefault(p => At(p, source, ours, result) <= source.FirstLine);
            foreach (var dest in new[] { ours, result, theirs }.Where(v => v != source))
            {
                var delta = anchor == null ? 0 : At(anchor, dest, ours, result) - At(anchor, source, ours, result);
                dest.ScrollLine(source.FirstLine + delta);
            }
        }
        finally { syncing = false; }
    }
    // The two lanes use live text anchors, so manual edits in the result move each
    // connection without changing which source chunk its arrow belongs to.
    sealed class MergeLane : Control
    {
        readonly MergeWindow window;
        readonly bool left;
        readonly List<(Rect Bounds, int Index, bool Apply)> hits = [];

        public MergeLane(MergeWindow window, bool left)
        {
            this.window = window;
            this.left = left;
            ClipToBounds = true;
            Tip(this, T("箭头接受此块，× 忽略此侧", "Arrow accepts the change, × ignores this side"));
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                foreach (var hit in hits)
                {
                    if (!hit.Bounds.Contains(e.GetPosition(this))) continue;
                    e.Handled = true;
                    window.index = hit.Index;
                    if (hit.Apply) window.Apply(hit.Index, left);
                    else window.Ignore(left);
                    return;
                }
            };
        }

        public override void Render(DrawingContext ctx)
        {
            hits.Clear();
            ctx.FillRectangle(Chrome, new Rect(Bounds.Size));
            double width = Bounds.Width;
            if (width < 36 || Bounds.Height <= 0) return;
            var src = left ? window.ours : window.theirs;
            var dst = window.result;
            for (int i = 0; i < window.parts.Length; i++)
            {
                var p = window.parts[i];
                var c = p.Chunk;
                if (c.Kind == (left ? MergeChunkKind.Theirs : MergeChunkKind.Ours)) continue;
                double start = ((left ? c.OursStart : c.TheirsStart) - src.FirstLine) * src.LineHeight;
                double end = start + Math.Max(1, (left ? c.OursCount : c.TheirsCount) * src.LineHeight);
                double target = (p.Start.Line - 1 - dst.FirstLine) * dst.LineHeight;
                double bottom = target + Math.Max(1, p.ResultLines * dst.LineHeight);
                if (Math.Max(end, bottom) < 0) continue;
                if (Math.Min(start, target) > Bounds.Height) break;
                bool conflict = c.Kind == MergeChunkKind.Conflict && p.Pending;
                var kind = p.Pending ? LineChangeKind.Modified : LineChangeKind.Added;
                var fill = conflict ? DiffColors.ConflictBlock(Dark) : DiffColors.Block(kind, Dark);
                var edge = conflict ? DiffColors.ConflictMarker(Dark) : DiffColors.Marker(kind, Dark);
                bool current = i == window.index;
                if (left) DiffColors.Ribbon(ctx, width, start, end, target, bottom, fill, edge, current);
                else DiffColors.Ribbon(ctx, width, target, bottom, start, end, fill, edge, current);
                if (!p.Pending || !(left ? p.OpenLeft : p.OpenRight)) continue;
                var y = start + src.LineHeight / 2;
                if (y < 0 || y > Bounds.Height) continue;
                var accept = new Rect(left ? width - 19 : 1, y - 8, 17, 16);
                var ignore = new Rect(left ? 1 : width - 19, y - 8, 17, 16);
                hits.Add((accept, i, true));
                hits.Add((ignore, i, false));
                ctx.DrawRectangle(current ? Selection : Base, new Pen(Jade, .8), accept);
                ctx.DrawRectangle(Base, new Pen(Dim, .6), ignore);
                double x = accept.Center.X, dx = left ? 3.5 : -3.5;
                var arrow = new Pen(Jade, 1.5);
                ctx.DrawLine(arrow, new(x - dx, y), new(x + dx, y));
                ctx.DrawLine(arrow, new(x, y - 3.5), new(x + dx, y));
                ctx.DrawLine(arrow, new(x, y + 3.5), new(x + dx, y));
                var cross = new Pen(Dim, 1.2);
                x = ignore.Center.X;
                ctx.DrawLine(cross, new(x - 3, y - 3), new(x + 3, y + 3));
                ctx.DrawLine(cross, new(x - 3, y + 3), new(x + 3, y - 3));
            }
        }
    }

    async Task Finish(ConflictSide? side)
    {
        if (side == null && parts.Any(p => p.Pending) && !await Forms.Confirm(this, Tr("merge.unresolved.title"),
            Tr("merge.unresolved.message", parts.Count(p => p.Pending)), Tr("merge.apply"))) return;
        if (side != null && !await Forms.Confirm(this, Tr(side == ConflictSide.Ours ? "conflicts.acceptOurs" : "conflicts.acceptTheirs"),
            T("将使用所选一侧的完整文件。", "Use the selected version for the entire file."))) return;
        confirmed = true;
        Close(new Resolution(side, side == null ? result.Text : null));
    }
}
