using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class ChangeReview
{
    sealed class Preview(ReviewFile file, bool keep) : IDisposable
    {
        public ReviewFile File = file;
        public bool Keep = keep;
        public Comparison? Input;
        public DiffView? Diff;
        public bool Editing => Diff is { Dirty: true } or { Saving: true };
        public CancellationTokenSource? Request;
        public DateTime Stamp;
        public string? Error;
        public bool Stale;
        public void Invalidate()
        {
            Request?.Cancel();
            Request = null;
            Error = null;
            Stale = true;
        }
        public void Dispose()
        {
            Invalidate();
            Diff?.Dispose();
            Input?.Dispose();
        }
    }

    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1.2) };
    readonly List<Preview> open = [];
    readonly StackPanel tabs = Line(0);
    readonly Border viewer = new(), fileTitle = new();
    Preview? active;
    long selectionNumber;

    internal IEnumerable<DiffView> Drafts => open.Where(doc => doc.Editing).Select(doc => doc.Diff!);
    internal ChangeScope Scope => scope;
    internal bool Editing => active?.Editing == true;
    internal (FileID ID, bool Keep)? SelectedFile => active == null ? null : (active.File.ID, active.Keep);

    internal async Task OpenFile(ReviewFile file, bool keep)
    {
        if (tabStrip == null && active is { } current && current.File.ID != file.ID)
        {
            if (current.Editing && !await current.Diff!.CanClose(host)) return;
            if (disposed || active != current) return;
            Close(current, false);
        }
        await OpenDocument(file, keep);
    }

    Task OpenDocument(ReviewFile file, bool keep)
    {
        if (disposed) return Task.CompletedTask;
        var doc = open.FirstOrDefault(d => d.File.ID == file.ID);
        if (doc == null)
        {
            if (open.FirstOrDefault(d => !d.Keep) is { } preview) Close(preview, false);
            doc = new(file, keep);
            open.Add(doc);
        }
        doc.Keep |= keep;
        return Select(doc);
    }

    Task Select(Preview doc)
    {
        if (disposed || !open.Contains(doc)) return Task.CompletedTask;
        active = doc;
        selectionNumber++;
        Reveal(doc.File);
        RenderDocuments();
        return ReadIfNeeded(doc, selected: true);
    }

    void Close(Preview doc, bool render = true)
    {
        int index = open.IndexOf(doc);
        if (index < 0) return;
        open.RemoveAt(index);
        if (doc == active) active = open.Count == 0 ? null : open[Math.Min(index, open.Count - 1)];
        doc.Dispose();
        if (!render) return;
        if (active != null) _ = Select(active);
        else RenderDocuments();
    }

    async Task CloseFile(Preview doc)
    {
        if (doc.Diff == null || await doc.Diff.CanClose(host)) Close(doc);
    }

    async Task CloseOthers(Preview doc)
    {
        if (!open.Contains(doc)) return;
        foreach (var other in open.Where(d => d != doc).ToArray())
        {
            if (other.Diff != null && !await other.Diff.CanClose(host)) break;
            Close(other, false);
        }
        await Select(doc);
    }

    internal void CheckFile()
    {
        if (!disposed && IsLoaded && active is { } doc) _ = ReadIfNeeded(doc, selected: false);
    }

    Task ReadIfNeeded(Preview doc, bool selected)
    {
        if (doc.Request != null || doc.Editing) return Task.CompletedTask;
        if (scope.Section(doc.File.ID.Version) is { Load: { } load } section)
            return selected && section.Status == null ? load() : Task.CompletedTask;
        if (doc.Stale || selected && doc.Input == null ||
            doc.Input?.LocalPath is { } path && File.GetLastWriteTimeUtc(path) != doc.Stamp)
            return Read(doc);
        return Task.CompletedTask;
    }

    internal async Task RefreshPreview(Func<Task> refresh)
    {
        var selection = selectionNumber;
        var doc = active;
        var file = doc?.File;
        await refresh();
        if (disposed || !IsLoaded || active != doc || selectionNumber != selection ||
            doc == null || doc.Request != null || doc.File.Revisions != file!.Revisions || doc.File.ID != file.ID) return;
        if (scope.Section(doc.File.ID.Version)?.Load is { } load) await load();
        else await Read(doc);
    }

    async Task Read(Preview doc)
    {
        if (doc.Editing) return;
        doc.Request?.Cancel();
        using var request = new CancellationTokenSource();
        doc.Request = request;
        bool retry = doc.Error != null || doc.Stale;
        doc.Error = null;
        if (active == doc && (doc.Input == null || retry)) RenderDocuments();
        Comparison? input = null;
        DiffView? diff = null;
        try
        {
            var file = doc.File;
            input = await file.Read(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (input.LocalPath != null) doc.Stamp = File.GetLastWriteTimeUtc(input.LocalPath);
            if (input.Before != null && input.After != null)
            {
                var working = file.Conflict || file.Kind == ChangeKind.Deleted ? null :
                    WorkingFile.Open(input.LocalPath, input.Encoding);
                if (doc.Diff?.Matches(input.Before, input.After) == true && doc.Diff.Working == working && doc.Input?.Left == input.Left &&
                    doc.Input.Right == input.Right)
                {
                    doc.Stale = false;
                    if (retry && active == doc) RenderDocuments();
                    return;
                }
                if (input.Before.Contains('\0') || input.After.Contains('\0')) throw new IOException(Tr("diff.binary"));
                diff = new DiffView(file.TreePath, input.Left, input.Right, input.Before, input.After, null, null, null,
                    copyPath: input.CopyPath, workingFile: working,
                    allowRestoreBlock: file.ID.Version == ChangeLayer.Opened && file.Kind == ChangeKind.Modified);
                diff.EditStateChanged += () =>
                {
                    if (doc.Editing)
                    {
                        doc.Keep = true;
                        doc.Request?.Cancel();
                    }
                    RenderTabs();
                };
                diff.Saved += () =>
                {
                    if (doc.Input?.LocalPath is { } path) doc.Stamp = File.GetLastWriteTimeUtc(path);
                    if (doc.File.ID.Version is ChangeLayer.Local or ChangeLayer.Worktree) _ = Guard(source.Refresh, host);
                };
                if (doc.Diff != null) diff.KeepPosition(doc.Diff);
                await diff.Compute(request.Token);
                request.Token.ThrowIfCancellationRequested();
            }
            if (input.Viewer is DiffSessionView next)
            {
                next.ReloadSource = () => Guard(Refresh, host);
                if (doc.Input?.Viewer is DiffSessionView prior)
                {
                    next.LayoutPreference = prior.LayoutPreference;
                    next.RestoreSettings(prior.CaptureSettings());
                    next.RestoreFocus(prior.CaptureFocus());
                }
            }
            doc.Diff?.Dispose();
            doc.Input?.Dispose();
            doc.Stale = false;
            doc.Input = input;
            doc.Diff = diff;
            diff = null;
            input = null;
            if (active == doc) RenderDocuments();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request.IsCancellationRequested) return;
            if (doc.Input?.LocalPath is { } path) doc.Stamp = File.GetLastWriteTimeUtc(path);
            doc.Stale = false;
            doc.Error = L10n.Message(error);
            if (doc == active) RenderDocuments();
        }
        finally
        {
            if (doc.Request == request) doc.Request = null;
            input?.Dispose();
            diff?.Dispose();
        }
    }

    void RenderDocuments()
    {
        Fit();
        UpdatePosition();
        RenderTabs();
        if (active == null)
        {
            fileTitle.Child = viewer.Child = null;
            return;
        }
        if (tabStrip == null)
            documents.Child ??= Rows("Auto,*", Columns("*,Auto", fileTitle, Line(1, previous, Pad(position, 4, 0), next)), viewer);
        else documents.Child ??= Rows("Auto,Auto,*",
            Pad(Columns("*,Auto", tabStrip(tabs, () => open.Select(d =>
                new Choice(d.File.Name + " · " + scope.Section(d.File.ID.Version)?.ShortTitle,
                    () => _ = Select(d), d.File.ID.Path, d == active,
                    d.File.Module ? IconId.Module : IconId.File, FilePath: d.File.TreePath))),
                Line(1, previous, Pad(position, 4, 0), next)), 0, 0, Chrome),
            fileTitle, viewer);
        RenderPreview();
    }

    void RenderTabs()
    {
        if (tabStrip == null) return;
        tabs.Children.Clear();
        var suffixes = TabSuffixes(open.Select(p => p.File), scope);
        foreach (var doc in open)
        {
            bool selected = doc == active;
            var label = Label((doc.Diff?.Dirty == true ? "●  " : "") + doc.File.Name, selected ? Ink : Dim, 13, selected);
            label.MaxWidth = 172;
            if (!doc.Keep) label.FontStyle = FontStyle.Italic;
            var title = Flat("", () => doc == active ? Task.CompletedTask : Select(doc));
            var content = Line(5, FileIcon.For(doc.File.TreePath, doc.File.Module), label);
            if (suffixes.TryGetValue(doc.File.ID, out var suffix))
            {
                var detail = Label(suffix, Dim, 11);
                detail.MaxWidth = 148;
                content.Children.Add(detail);
            }
            title.Content = content;
            title.DoubleTapped += (_, _) => { doc.Keep = true; _ = Select(doc); };
            var tooltip = doc.File.ID.Path + "   " + scope.Section(doc.File.ID.Version)?.ShortTitle;
            var tab = new Border
            {
                Child = FileTabs.Header(host, title, tooltip, () => CloseFile(doc), () => CloseOthers(doc),
                    () => doc.File.ID.Path),
                BorderThickness = new(0, 0, 0, 2), BorderBrush = selected ? Jade : Brushes.Transparent,
                Padding = new(2, 2), Background = selected ? Base : Brushes.Transparent
            };
            tabs.Children.Add(tab);
            if (selected) Dispatcher.UIThread.Post(() => tab.BringIntoView(), DispatcherPriority.Loaded);
        }
    }

    void RenderPreview()
    {
        if (active == null) return;
        var current = active;
        fileTitle.Child = VersionBar(current);
        fileTitle.BorderBrush = Rule;
        fileTitle.BorderThickness = new(0, 1, 0, 1);
        if (current.Stale)
        {
            var section = scope.Section(current.File.ID.Version);
            if (section is { Status: { } message, Loading: false, Load: { } retryLoad })
            {
                var retry = Btn(Tr("review.preview.retry"), retryLoad);
                retry.HorizontalAlignment = H.Left;
                viewer.Child = Pad(Stack(10, Wrap(message, Yellow), retry), 16, 14);
            }
            else viewer.Child = Pad(Wrap(section?.Status ?? Tr("review.preview.readingDiff"), Dim), 16, 14);
        }
        else if (current.Error != null)
        {
            var retry = Btn(Tr("review.preview.retry"), () => Read(current));
            retry.HorizontalAlignment = H.Left;
            var actions = Line(8, retry);
            if (current.File.Conflict && current.File.Open != null)
                actions.Children.Add(Btn(Tr("git.action.resolveConflicts"), current.File.Open));
            viewer.Child = Pad(Stack(12, Wrap(current.Error, Yellow), actions), 16, 18);
        }
        else viewer.Child = current.Input?.Viewer ?? (Control?)current.Diff ??
            Pad(Label(Tr("review.preview.readingDiff"), Dim), 16, 14);
    }

    internal bool HandleKey(KeyEventArgs e, KeyModifiers modifiers)
    {
        if (HandleNavigation(e.Key, modifiers) || HandleP4Navigation(e.Key, modifiers)) return true;
        if (modifiers == KeyModifiers.Control && tree.IsKeyboardFocusWithin && scope.OpenSubmit != null)
        {
            if (e.Key is Key.S or Key.Enter) { _ = OpenSubmit(SubmitSelection()); return true; }
            if (e.Key == Key.R) { _ = Guard(() => RevertSelected(OpenedSelection()), host); return true; }
        }
        if (!filter.IsKeyboardFocusWithin && active?.Input?.Viewer is DiffSessionView asset && asset.HandleShortcut(e)) return true;
        if (modifiers == KeyModifiers.None && e.Key == Key.F5) _ = Guard(Refresh, host);
        else if (modifiers == KeyModifiers.Control && e.Key == Key.F && active?.Diff is { } diff)
            diff.Focused.Find(false);
        else if (modifiers == KeyModifiers.Control && e.Key == Key.S && active?.Diff is { Working: not null } editor)
            _ = Guard(editor.SaveEdits, host);
        else if (modifiers == KeyModifiers.Control && e.Key == Key.W && active != null) _ = Guard(() => CloseFile(active), host);
        else if (e.Key == Key.Tab && modifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift) &&
                 active != null && open.Count > 1)
            _ = Select(open[(open.IndexOf(active) + (modifiers.HasFlag(KeyModifiers.Shift) ? open.Count - 1 : 1)) % open.Count]);
        else if (e.Key == Key.F7 && modifiers is KeyModifiers.None or KeyModifiers.Shift && active?.Diff != null)
            active.Diff.Move(modifiers == KeyModifiers.Shift ? -1 : 1);
        else return false;
        return true;
    }
}
