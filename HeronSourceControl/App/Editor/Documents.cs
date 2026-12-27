using System.Text;

namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    sealed class Document(Root owner, string id, string title, Control view) : IDisposable
    {
        public readonly Root Owner = owner;
        public readonly string Id = id;
        public readonly string Title = title;
        public string IconPath { get; init; } = title;
        public Control View = view;
        public string? RevisionHash;
        public IDisposable? AssetFiles;
        public string? File;
        public string? FullPath => File == null ? null : Owner.Resolve(File);
        public CodeView? Code => View as CodeView;
        public DiffView? Diff => View as DiffView;
        public FileData? Saved;
        public bool Dirty, Loading, Module;
        public bool Reloading;
        public int Generation;
        public string? Head;
        public string Baseline = "";
        public BlameResult? Blame;
        public void Dispose()
        {
            Generation++;
            (View as IDisposable)?.Dispose();
            if (AssetFiles is { } files)
            {
                if (View is HeronUAssetDiff.DiffSessionView viewer) viewer.ReleaseFilesWhenIdle(files);
                else files.Dispose();
                AssetFiles = null;
            }
        }
    }
    sealed record FileData(string Text, bool Bom, DateTime Timestamp, long Size);
    readonly List<Document> openDocs = [];
    readonly Border documentBody = new(), historyTab = new();
    readonly StackPanel strip = Line(3);
    Document? activeDoc;
    CodeView? ActiveCode => activeDoc?.Code ?? activeDoc?.Diff?.Focused;
    public bool CanSave => activeDoc?.File != null;
    internal IEnumerable<string> DirtyPaths => openDocs.Where(d => d.Dirty || d.Diff?.Saving == true)
        .Select(d => d.FullPath ?? d.Diff?.Working?.Path).OfType<string>();
    internal bool IsDirty(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return DirtyPaths.Contains(fullPath, Paths) || host.EditingFile(fullPath);
    }
    void TrackEdits(Document doc)
    {
        if (doc.Diff is not { Working: not null } diff) return;
        diff.EditStateChanged += () =>
        {
            doc.Dirty = diff.Dirty;
            UpdateTabs();
        };
        diff.Saved += () => _ = Guard(() => Refresh(false), host);
    }
    void BuildDocuments()
    {
        var tabs = FileTabs.Strip(host, strip, () => openDocs.Where(d => d.Owner == Target)
            .Select(d => new Choice(d.Title, () => SelectDocument(d), d.FullPath ?? d.Id, d == activeDoc,
                d.Module ? IconId.Module : IconId.File, FilePath: d.IconPath)));
        documents.Child = Card(Rows("Auto,*", Bar(Columns("Auto,*", historyTab, tabs)), documentBody));
        SelectDocument(null);
    }
    void UpdateTabs()
    {
        strip.Children.Clear();
        historyTab.Child = null;
        void Add(Document? doc, string title, string tooltip)
        {
            var b = Flat("", () => SelectDocument(doc));
            var name = Label(title, doc == activeDoc ? Ink : Dim, 12, doc?.Dirty == true);
            name.MaxWidth = 210;
            b.Content = Line(6, doc == null ? Icons.Create(IconId.History, 14, activeDoc == null ? Jade : Dim)
                : FileIcon.For(doc.IconPath, doc.Module), name);
            var contents = doc == null ? (Control)Tip(b, tooltip) : FileTabs.Header(host, b, tooltip,
                () => CloseDocument(doc), async () =>
                {
                    foreach (var other in openDocs.Where(d => d.Owner == doc.Owner && d != doc).ToArray())
                        if (!await CloseDocument(other)) break;
                }, () => doc.FullPath ?? doc.Id,
                () => [Item(Tr("git.action.showHistory"), () => FileHistory(doc.Owner, doc.File!), doc.File != null)]);
            var marker = Pad(contents, 1, 0, doc == activeDoc ? SectionFill : Brushes.Transparent);
            marker.BorderThickness = new(0, 0, 0, 2);
            marker.BorderBrush = doc == activeDoc ? Jade : Brushes.Transparent;
            if (doc == null) historyTab.Child = marker;
            else
            {
                strip.Children.Add(marker);
                if (doc == activeDoc) Dispatcher.UIThread.Post(() => marker.BringIntoView(), DispatcherPriority.Loaded);
            }
        }
        if (!logBelow) Add(null, LogTitle, Target.Name + " / " + LogTitle);
        foreach (var d in openDocs.Where(d => d.Owner == Target))
            Add(d, (d.Dirty ? "●  " : "") + d.Title, d.FullPath ?? d.Id);
        if (logBelow && strip.Children.Count == 0) strip.Children.Add(Pad(Label(T("编辑器", "Editor"), Dim, 12), 5, 4));
    }
    void CycleDocument(int direction)
    {
        var tabs = openDocs.Where(d => d.Owner == Target).Cast<Document?>().ToList();
        if (!logBelow) tabs.Insert(0, null);
        if (tabs.Count == 0) return;
        int at = tabs.IndexOf(activeDoc);
        SelectDocument(tabs[(at + direction + tabs.Count) % tabs.Count]);
    }

    void SelectDocument(Document? doc)
    {
        if (doc != null && doc.Owner != Target && Roots.Contains(doc.Owner)) SelectRoot(doc.Owner);
        activeDoc = doc;
        // Keep the selected commit's tree in place so the next file can open alongside this one.
        bool besideTree = !logBelow && doc?.RevisionHash is { } hash && logList.SelectedItem is Revision row &&
            row.Root == doc.Owner && row.Entry.Hash == hash;
        if (!besideTree && logContent.Child != historyBody) logContent.Child = historyBody;
        if (!logBelow && (doc == null || besideTree))
        {
            documentBody.Child = logPanel;
            if (besideTree) logContent.Child = doc!.View;
        }
        else if (doc != null) documentBody.Child = doc.View;
        else
        {
            var empty = Stack(14, Label(AppInfo.ProductName, Dim, 22, true), Label(Tr("editor.empty.commit") + "     Ctrl+K", Dim),
                Label(Tr("editor.empty.project") + "     Alt+1", Dim), Label(Tr("editor.empty.update") + "     Ctrl+T", Dim),
                Label(Tr("editor.empty.push") + "     Ctrl+Shift+K", Dim));
            empty.HorizontalAlignment = H.Center;
            empty.VerticalAlignment = V.Center;
            documentBody.Child = empty;
        }
        UpdateTabs();
        HighlightRail();
        UpdateLocation();
        if (doc?.Code != null) doc.Code.Editor.Focus();
    }
    void UpdateLocation()
    {
        if (ActiveCode is { } view)
        {
            var caret = view.Editor.TextArea.Caret;
            location.Text = $"{caret.Line}:{caret.Column}    {(activeDoc?.Saved?.Text.Contains("\r\n") == true ? "CRLF" : "LF")}    UTF-8";
        }
        else
        {
            int count = logList.ItemCount;
            location.Text = Target.Branch + (count > 0 ? "    " + T($"{count} 次提交", count == 1 ? "1 commit" : $"{count} commits") : "");
        }
    }
    Document? FindDoc(Root root, string id) => openDocs.FirstOrDefault(d => d.Owner == root && Paths.Equals(d.Id, id));
    void Put(Document doc)
    {
        if (disposed || !Roots.Contains(doc.Owner)) { doc.Dispose(); return; }
        if (FindDoc(doc.Owner, doc.Id) is { } existing)
        {
            if (existing.Dirty) { doc.Dispose(); SelectDocument(existing); return; }
            openDocs[openDocs.IndexOf(existing)] = doc;
            existing.Dispose();
        }
        else openDocs.Add(doc);
        SelectDocument(doc);
    }
    void ShowText(Root root, string title, string text) => Put(new(root, "text:" + title, title, new CodeView(title, text)));

    static FileData ReadFile(string file)
    {
        var info = new FileInfo(file);
        if (info.Length > 32 * 1024 * 1024) throw new IOException(T("文件超过 32 MiB，已停止在编辑器中载入。", "File exceeds the 32 MiB editor limit."));
        var bytes = File.ReadAllBytes(file);
        bool bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        if (bytes.Contains((byte)0)) throw new IOException(Tr("editor.unsupported.win", Path.GetFileName(file)));
        var text = new UTF8Encoding(false, true).GetString(bytes.AsSpan(bom ? 3 : 0));
        return new(text, bom, info.LastWriteTimeUtc, bytes.Length);
    }
    async Task OpenFile(Root owner, string path, int? line = null)
    {
        if (IsUnrealAsset(path))
        {
            var local = new AssetVersion(path, null, T("工作区", "Working tree"));
            await ShowAsset(owner, "asset:" + path, Path.GetFileName(path), local, local, inspect: true);
            return;
        }
        var full = owner.Resolve(path);
        if (FindDoc(owner, full) is { } existing)
        {
            SelectDocument(existing);
            if (line != null) existing.Code!.Reveal(line.Value);
            return;
        }
        var data = await Task.Run(() => ReadFile(full));
        if (disposed || !Roots.Contains(owner)) return;
        var code = new CodeView(path, data.Text, true, true);
        var doc = new Document(owner, full, Path.GetFileName(path), code) { File = path, Saved = data };
        code.Editor.TextChanged += (_, _) =>
        {
            if (doc.Reloading) return;
            bool changed = code.Text != doc.Saved!.Text;
            if (doc.Dirty != changed) { doc.Dirty = changed; UpdateTabs(); }
            _ = Guard(() => MarkEdits(doc), host);
        };
        code.Editor.TextArea.Caret.PositionChanged += (_, _) => { if (activeDoc == doc) UpdateLocation(); };
        code.ClickLine = i =>
        {
            if (code.Findings.TryGetValue(i, out var finding)) ShowFinding(finding);
            else if (code.ShowBlame && code.Annotation?.Invoke(i) is { IsUncommitted: false } c) _ = Guard(() => JumpTo(owner, c.Hash), host);
            else code.Reveal(i);
        };
        MenuFor(code.Children[0], () =>
        [
            Item(Tr(code.ShowBlame ? "git.action.closeAnnotations" : "git.action.annotate"), () => Annotate(doc)),
            Item(Tr("git.action.showHistory"), () => FileHistory(owner, path)),
        ]);
        Put(doc);
        if (line != null) code.Reveal(line.Value);
        _ = Guard(() => LoadBaseline(doc), host);
        MarkFindings();
    }

    async Task LoadBaseline(Document doc)
    {
        var hash = doc.Head = doc.Owner.State.Branch.Oid;
        int generation = ++doc.Generation;
        var path = doc.File!;
        var code = doc.Code!;
        var repo = doc.Owner.Repo;
        var baseline = hash == null ? "" : await Task.Run(() => repo.FileAtRevision(hash, path) ?? "");
        if (generation != doc.Generation || disposed) return;
        doc.Baseline = baseline;
        doc.Blame = null;
        await MarkEdits(doc, false);
        if (generation != doc.Generation || disposed) return;
        if (hash != null && (EditorSettings.InlineBlame || code.ShowBlame))
        {
            try
            {
                var (blame, email) = await Task.Run(() => (repo.Blame(path, hash), repo.UserEmail()));
                if (generation != doc.Generation || disposed) return;
                doc.Blame = blame;
                code.UserEmail = email;
                code.Redraw();
            }
            catch (CoreException) { if (code.ShowBlame) Notice(Tr("annotate.failed", doc.Title), true); }
        }
    }

    async Task MarkEdits(Document doc, bool debounce = true)
    {
        var code = doc.Code!;
        int version = code.Version, generation = doc.Generation;
        if (debounce) await Task.Delay(240);
        if (version != code.Version || generation != doc.Generation || disposed) return;
        string text = code.Text, original = doc.Baseline;
        var changes = await Task.Run(() => CoreApi.LineChanges(original, text));
        if (version != code.Version || generation != doc.Generation || disposed) return;
        code.Marks.Clear();
        int old = 0, next = 0;
        int?[] map = new int?[code.Editor.LineCount];
        foreach (var c in changes)
        {
            while (next < c.Start && next < map.Length) map[next++] = old++;
            for (int i = 0; i < Math.Max(1, c.Count); i++)
                code.Marks[Math.Min(map.Length - 1, (int)c.Start + i)] = new(c.Kind);
            next += (int)c.Count;
            old += (int)c.BaseCount;
        }
        while (next < map.Length) map[next++] = old++;
        code.Annotation = i =>
        {
            if (i < 0 || i >= map.Length || map[i] is not int idx || doc.Blame is not { } b || idx >= b.Lines.Length) return null;
            return b.Lines[idx] < b.Commits.Length ? b.Commits[b.Lines[idx]] : null;
        };
        code.Redraw();
    }
    async Task Annotate(Document doc)
    {
        if (doc.Code == null || doc.File == null) return;
        doc.Code.ShowBlame = !doc.Code.ShowBlame;
        if (doc.Code.ShowBlame && doc.Blame == null) await LoadBaseline(doc);
        doc.Code.Redraw();
    }

    public async Task SaveActive()
    {
        if (activeDoc is { Dirty: true } doc) await Save(doc);
    }
    async Task<bool> Save(Document doc)
    {
        if (doc.Diff is { } diff) return await diff.SaveEdits();
        if (doc.Code == null || doc.FullPath is not string path || doc.Saved == null) return true;
        var saved = doc.Saved;
        bool changed = !File.Exists(path) || (await Task.Run(() => ReadFile(path))).Text != saved.Text;
        if (changed && !await Forms.Confirm(host, T("外部文件已改变", "File changed on disk"), path,
            T("覆盖磁盘文件", "Overwrite file"))) return false;
        string text = doc.Code.Text;
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(saved.Bom, true));
        var file = new FileInfo(path);
        doc.Saved = new(text, saved.Bom, file.LastWriteTimeUtc, file.Length);
        doc.Dirty = doc.Code.Text != text;
        UpdateTabs();
        Notice(T("已保存  ", "Saved  ") + path);
        await Refresh(false);
        return !doc.Dirty;
    }

    async Task RefreshEditors()
    {
        foreach (var doc in openDocs.Where(d => d.File != null).ToArray())
        {
            if (disposed || !openDocs.Contains(doc)) continue;
            var path = doc.FullPath!;
            var info = new FileInfo(path);
            if (info.Exists && (doc.Saved?.Timestamp != info.LastWriteTimeUtc || doc.Saved.Size != info.Length))
            {
                if (!doc.Dirty)
                {
                    FileData data;
                    try { data = await Task.Run(() => ReadFile(path)); }
                    catch (IOException) { continue; }
                    if (doc.Dirty || !openDocs.Contains(doc)) continue;
                    var code = doc.Code!;
                    doc.Saved = data;
                    if (code.Text != data.Text)
                    {
                        int caret = code.Editor.CaretOffset;
                        doc.Reloading = true;
                        try
                        {
                            code.Editor.Document.Replace(0, code.Text.Length, data.Text);
                            code.Editor.CaretOffset = Math.Min(caret, data.Text.Length);
                        }
                        finally { doc.Reloading = false; }
                        await MarkEdits(doc, false);
                    }
                }
                else Notice(T("外部修改，已保留编辑缓冲区  ", "External edit, local buffer kept  ") + doc.Title, true);
            }
            if (doc.Head != doc.Owner.State.Branch.Oid) _ = Guard(() => LoadBaseline(doc), host);
        }
    }
    async Task<bool> ConfirmEditor(Document d)
    {
        if (d.Diff is { Saving: true }) return false;
        if (!d.Dirty) return true;
        SelectDocument(d);
        if (d.Diff is { } diff) return await diff.CanClose(host);
        return await Forms.ConfirmSave(host, d.FullPath!, () => Save(d));
    }

    async Task<bool> ConfirmEditors()
    {
        foreach (var doc in openDocs.ToArray()) if (!await ConfirmEditor(doc)) return false;
        return true;
    }
    public async Task CloseActive()
    {
        if (activeDoc != null) await CloseDocument(activeDoc);
    }
    async Task<bool> CloseDocument(Document d)
    {
        if (!await ConfirmEditor(d)) return false;
        var at = openDocs.IndexOf(d);
        if (at < 0) return true;
        openDocs.RemoveAt(at);
        d.Dispose();
        if (activeDoc == d) SelectDocument(openDocs.Take(at).LastOrDefault(item => item.Owner == Target)
            ?? openDocs.Skip(at).FirstOrDefault(item => item.Owner == Target));
        else UpdateTabs();
        return true;
    }
    async Task<bool> CloseDocuments(Root root)
    {
        foreach (var doc in openDocs.Where(d => d.Owner == root).ToArray()) if (!await CloseDocument(doc)) return false;
        return true;
    }
    void DisposeEditors()
    {
        foreach (var doc in openDocs) doc.Dispose();
        openDocs.Clear();
    }
    void SaveSession()
    {
        foreach (var root in Roots)
            Settings.Set("editors." + root.Folder, openDocs.Where(d => d.File != null && d.Owner == root).Select(d => d.File!));
        Settings.Set("active." + Primary.Folder, activeDoc?.FullPath);
    }
    async Task RestoreEditors()
    {
        var active = Settings.GetString("active." + Primary.Folder);
        foreach (var root in Roots)
        {
            foreach (var path in Settings.GetStringList("editors." + root.Folder))
            {
                if (!File.Exists(root.Resolve(path))) continue;
                try { await OpenFile(root, path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { Notice(ex.Message, true); }
            }
        }
        var selected = openDocs.FirstOrDefault(d => active != null && Paths.Equals(active, d.FullPath));
        if (selected == null && Target != Primary) SelectRoot(Primary);
        SelectDocument(selected);
    }

    async Task FileHistory(Root root, string path)
    {
        var list = List<FileRevision>(r => Pad(Columns("92,*,147,142", Label(ShortId(r.Hash), Jade, 12),
            Label(r.Subject), Label(r.AuthorName, Dim, 12), Label(LogDates.Short(r.AuthorTime), Dim, 12)), 6, 5));
        var versions = await Task.Run(() => root.Repo.FileHistory(path, 500));
        list.ItemsSource = versions;
        var win = Forms.Dialog(Tr("git.action.showHistory") + "  ·  " + path, 850, 510);
        Task Show(FileRevision r)
        {
            win.Close();
            return CommitDiff(root, r.Hash, r.Parents.FirstOrDefault(), new(r.Path, r.OrigPath, r.Kind));
        }
        UI.Activate<FileRevision>(list, Show);
        MenuFor(list, () => list.SelectedItem is FileRevision r ?
        [
            Item(Tr("commit.action.showDiff"), () => Show(r)),
            Item(T("显示日志", "Show in log"), () => { win.Close(); return JumpTo(root, r.Hash); }),
            Item(T("复制提交哈希", "Copy hash"), () => CopyText(win, r.Hash)),
            Item(T("与工作区比较", "Compare with working tree"), () =>
            {
                win.Close();
                return WorkingDiff(root, r.Hash, new(path, r.Path, ChangeKind.Modified));
            }),
        ] : []);
        win.Content = Pad(Rows("36,*", Label(path + "    ·    " + Tr("history.count", versions.Length)), list));
        await win.ShowDialog(host);
    }
}
