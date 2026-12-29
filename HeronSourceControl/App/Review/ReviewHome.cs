using System.Text.Json;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    readonly Border review = new(), scopeBody = new(), scopeStatus = new();
    readonly Dictionary<string, ChangeSource> sources = [];
    readonly Dictionary<ScopeID, ScopeView> views = [];
    readonly List<ScopeID> pins = [];
    readonly HashSet<string> shelvesExpanded = [];
    readonly List<P4Changes> clients = [];
    readonly CancellationTokenSource reviewLifetime = new();
    ScopeID? selectedScope, activePin;
    ScopeID? ActiveID => activePin ?? selectedScope;
    ScopeView? ActiveReview => ActiveID is { } id ? views.GetValueOrDefault(id) : null;
    Grid board = null!;
    ListBox navigation = null!;
    GridSplitter scopeSplitter = null!;
    bool restoring;
    sealed record NavRow(ChangeSource Source, int Depth, ChangeScope? Scope = null, int Shelves = 0);

    void BuildReview()
    {
        addSource.Click += (_, _) => Popup(addSource, ProjectMenu());
        var refresh = Tool(IconId.Refresh, T("刷新全部", "Refresh all"), RefreshAll);
        var top = Bar(Columns("*,Auto", Pad(Label(T("工作副本", "Working copies"), Ink, 13, true), 7, 0), refresh));
        navigation = List<NavRow>(NavigationRow);
        navigation.Background = Chrome;
        FileTree.Connect<NavRow>(navigation, row => row.Depth,
            row => row.Shelves > 0, row => !shelvesExpanded.Contains(row.Source.ID), row =>
            {
                if (row.Shelves > 0)
                {
                    if (!shelvesExpanded.Add(row.Source.ID)) shelvesExpanded.Remove(row.Source.ID);
                    RenderNavigation();
                }
                else if (row.Scope != null) ShowScope(row.Scope.ID);
                else if (row.Source.Scopes.FirstOrDefault(s => !s.Empty && !s.ShelfOnly) is { } first) ShowScope(first.ID);
                else if (!row.Source.Provider.MultipleScopes && row.Source.Scopes.Length == 1) ShowScope(row.Source.Scopes[0].ID);
                else if (row.Source.Scopes.Any(s => s.ShelfOnly))
                {
                    shelvesExpanded.Add(row.Source.ID);
                    RenderNavigation();
                }
                return Task.CompletedTask;
            }, row =>
            {
                if (row.Scope != null) Pin(row.Scope.ID);
                else if (row.Shelves == 0) row.Source.Manage();
                return Task.CompletedTask;
            });
        var side = Pad(Rows("Auto,*", top, navigation), 0, 0, Chrome);
        scopeSplitter = Divider(width: 2);
        board = Columns("295,Auto,*", side, scopeSplitter, scopeBody);
        board.SizeChanged += (_, _) => FitNavigation();
        board.ColumnDefinitions[2].MinWidth = 530;
        scopeSplitter.DragCompleted += (_, _) => Settings.Set("review.split", side.Bounds.Width);
        scopeStatus.Background = Chrome;
        scopeStatus.BorderThickness = new(0, 1, 0, 0);
        scopeStatus.BorderBrush = Rule;
        scopeStatus.Padding = new(14, 4);
        review.Child = Rows("*,28", board, scopeStatus);
        Activated += (_, _) =>
        {
            if (InPerforce) perforce?.OnActivated();
            if (!InReview) return;
            ActiveReview?.CheckFile();
            foreach (var client in clients)
                if (activePin == null || activePin.Source == client.ID) _ = client.OnActivated();
        };
    }

    internal void ReviewChanged(Root root)
    {
        var page = tabs.FirstOrDefault(t => t.Roots.Contains(root));
        if (page != null) ReviewChanged(page.GitSource(root));
    }

    internal void ReviewChanged(ChangeSource source)
    {
        if (closing) return;
        // A P4 file can be reopened in another CL while the user is in an editor.
        // Follow the file in My changes, but never retarget a pinned changelist.
        var previousID = ActiveID;
        var focus = InReview && activePin == null && ActiveReview?.Editing != true ? ActiveReview?.SelectedFile : null;
        var moved = focus is { } file ? source.FindMoved(file.ID) : null;
        // A CL can be removed or emptied while its file is being edited.
        // Keep the draft reachable until it is saved or explicitly discarded.
        foreach (var (id, view) in views)
            if (id.Source == source.ID && view.Drafts.Any() && !source.Scopes.Any(s => s.ID == id && !s.Empty))
                source = source with { Scopes = [..source.Scopes.Where(s => s.ID != id), view.Scope] };
        bool first = sources.Count == 0;
        sources[source.ID] = source;
        if (first && current == null && !InPerforce) main.Child = review;
        foreach (var scope in source.Scopes)
            if (views.TryGetValue(scope.ID, out var view)) view.Update(source, scope);
        if (source.Complete && source.Provider.MultipleScopes)
        {
            var present = source.Scopes.Select(s => s.ID).ToHashSet();
            bool Removed(ScopeID id) => id.Source == source.ID && !present.Contains(id);
            if (activePin != null && Removed(activePin)) activePin = null;
            if (moved != null) selectedScope = moved.ID.Scope;
            else if (selectedScope?.Source == source.ID && !source.Scopes.Any(s => s.ID == selectedScope && !s.Empty))
                selectedScope = source.Scopes.FirstOrDefault(s => s.Count > 0)?.ID ?? (Removed(selectedScope) ? null : selectedScope);
            if (pins.RemoveAll(Removed) > 0) SavePins();
            foreach (var id in views.Keys.Where(Removed).ToArray())
            {
                views[id].Dispose();
                views.Remove(id);
            }
        }
        selectedScope ??= FirstScope();
        RenderNavigation();
        if (InReview && (previousID != ActiveID || ActiveID == null || ActiveID.Source == source.ID)) DisplayScope();
        if (moved != null && focus is { } previous && ActiveReview is { } target)
            _ = target.OpenFile(moved, previous.Keep);
        if (first || current == null) RebuildHeader();
    }

    ScopeID? FirstScope()
    {
        var scopes = sources.Values.SelectMany(s => s.Scopes).ToArray();
        return (scopes.FirstOrDefault(s => s.Count > 0) ??
                sources.Values.FirstOrDefault(s => !s.Provider.MultipleScopes)?.Scopes.FirstOrDefault())?.ID;
    }

    internal void ForgetRoot(Root root) => RemoveSource(WorkspaceView.SourceID(root));
    internal IEnumerable<string> DirtyPaths => views.Values.SelectMany(v => v.Drafts).Select(d => d.Working?.Path).OfType<string>()
        .Concat(p4Editor?.DirtyPaths ?? []).Concat(tabs.SelectMany(t => t.DirtyPaths));
    internal bool EditingFile(string path) => DirtyPaths.Contains(path, Paths);

    internal async Task<bool> ConfirmReviewEdits(string? source = null)
    {
        var drafts = views.Where(v => source == null || v.Key.Source == source).SelectMany(v => v.Value.Drafts);
        foreach (var diff in drafts.ToArray())
            if (!await diff.CanClose(this)) return false;
        return true;
    }

    void RemoveSource(string key)
    {
        sources.Remove(key);
        shelvesExpanded.Remove(key);
        pins.RemoveAll(id => id.Source == key);
        if (activePin?.Source == key) activePin = null;
        if (selectedScope?.Source == key) selectedScope = FirstScope();
        foreach (var id in views.Keys.Where(i => i.Source == key).ToArray())
        {
            views[id].Dispose();
            views.Remove(id);
        }
        SavePins();
        RenderNavigation();
        DisplayScope();
        if (sources.Count == 0 && InReview) main.Child = Welcome();
        RebuildHeader();
    }

    public void ShowHome()
    {
        HideDropdown();
        current = null;
        activePin = null;
        selectedScope ??= FirstScope();
        main.Child = sources.Count == 0 ? Welcome() : review;
        RenderNavigation();
        DisplayScope();
        RebuildHeader();
    }

    void ShowScope(ScopeID id)
    {
        selectedScope = id;
        ShowHome();
    }

    public async Task OpenReviewFolder(string path)
    {
        if (!Directory.Exists(Path.Combine(path, ".git")) && !File.Exists(Path.Combine(path, ".git")))
            throw new IOException(T("子模块尚未初始化。", "Submodule is not initialized."));
        await Open(path);
    }

    void ShowPin(ScopeID id)
    {
        HideDropdown();
        current = null;
        activePin = id;
        main.Child = review;
        DisplayScope();
        RebuildHeader();
    }

    internal void Pin(ScopeID id, bool select = true)
    {
        if (!pins.Contains(id)) { pins.Add(id); SavePins(); }
        if (select) ShowPin(id);
        else RebuildHeader();
    }

    void Unpin(ScopeID id)
    {
        pins.Remove(id);
        SavePins();
        if (activePin == id) ShowHome();
        else { DisplayScope(); RebuildHeader(); }
    }

    void FitNavigation()
    {
        bool showList = activePin == null;
        board.Children[0].IsVisible = scopeSplitter.IsVisible = showList;
        var column = board.ColumnDefinitions[0];
        var available = board.Bounds.Width > 0 ? board.Bounds.Width : Width;
        column.MinWidth = showList ? 200 : 0;
        column.MaxWidth = Math.Max(200, available - 540);
        var preferred = Math.Clamp(available - 900, 212, 314);
        column.Width = new(showList ? Math.Clamp(Settings.GetDouble("review.split", preferred), 200, column.MaxWidth) : 0);
    }

    void DisplayScope()
    {
        FitNavigation();
        if (ActiveID is not { } id || !sources.TryGetValue(id.Source, out var source) ||
            source.Scopes.FirstOrDefault(s => s.ID == id) is not { } scope)
        {
            var error = sources.Values.FirstOrDefault(s => s.Failed);
            var info = error?.Status ?? sources.Values.FirstOrDefault(s => s.P4SubmitMessage != null)?.P4SubmitMessage
                ?? (sources.Values.Any(s => s.Status != null)
                ? T("正在读取变更…", "Reading changes…") : T("暂无本地变更", "No local changes"));
            scopeBody.Child = Pad(Wrap(info, error == null ? Dim : Yellow), 25, 20);
            scopeStatus.Child = null;
            return;
        }
        if (!views.TryGetValue(id, out var view))
        {
            view = new ScopeView(this, source, scope);
            views.Add(id, view);
        }
        scopeBody.Child = view;
        view.Activate(pins.Contains(id));
        scopeStatus.Child = Columns("*,Auto",
            Label($"{source.Name}   /   {scope.Title}    {scope.Summary}", Dim, 12),
            Label(source.Status ?? source.P4SubmitMessage ?? (scope.ShelfOnly ? T("仅有搁置版本", "Shelved only") : source.Location),
                source.Failed ? Yellow : Dim, 12));
        // Explicitly kept files survive trips through other working copies.
        view.LastUsed = Environment.TickCount64;
        foreach (var old in views.Where(p => p.Key != selectedScope && !pins.Contains(p.Key) && !p.Value.HasKeptFiles)
                     .OrderByDescending(p => p.Value.LastUsed).Skip(3).ToArray())
        {
            old.Value.Dispose();
            views.Remove(old.Key);
        }
    }

    static Control MixedMark(bool shelf)
    {
        var pencil = Icons.Create(IconId.Edit, shelf ? 11 : 13, Yellow);
        pencil.VerticalAlignment = V.Top;
        pencil.HorizontalAlignment = H.Left;
        var extra = shelf ? Icons.Create(IconId.Tray, 10, Tone("InfoFgBrush")) : Icons.Create(IconId.Check, 11, Green);
        extra.VerticalAlignment = V.Bottom;
        extra.HorizontalAlignment = H.Right;
        return new Grid { Width = 16, Height = 16, Children = { pencil, extra } };
    }

    static (Control Mark, string Text) ScopeState(ChangeScope scope)
    {
        var sections = scope.Sections;
        if (scope.Section(ChangeLayer.Conflict) is { } conflict)
            return (Icons.Create(IconId.SeverityWarning, 16, Red), $"{conflict.Title} {conflict.Files.Length}");
        if (scope.ShelfOnly) return (Icons.Create(IconId.Tray, 16, Tone("InfoFgBrush")), scope.Summary);
        if (sections.Any(s => s.Shelf))
            return (MixedMark(true), Empty(scope.Summary) ?? T("已打开 · 已搁置", "Opened and shelved"));
        if (scope.Section(ChangeLayer.Index) != null && scope.Section(ChangeLayer.Worktree) != null)
            return (MixedMark(false), T("部分暂存", "Partially staged"));
        return sections switch
        {
            [{ ID: ChangeLayer.Index } staged] => (Icons.Create(IconId.Check, 16, Green), staged.ShortTitle),
            [{ ID: ChangeLayer.Worktree or ChangeLayer.Opened } edit] => (Icons.Create(IconId.Edit, 16, Yellow), Empty(scope.Summary) ?? edit.ShortTitle),
            _ => (Icons.Create(IconId.Edit, 16, Dim), scope.Summary)
        };
    }

    Control ScopeRow(ChangeScope scope, int depth)
    {
        var (mark, summary) = ScopeState(scope);
        var title = Pad(Label(scope.Title, Ink, 13), 6, 0);
        var count = scope.ShelfOnly ? "" : scope.Count.ToString();
        var rowView = Columns("16,Auto,*,Auto", mark, title, Label(summary, Dim, 12), Pad(Label(count, Dim, 12), 4, 0));
        rowView.Margin = new(Math.Min(6, depth - 1) * 16, 0, 0, 0);
        var result = Pad(rowView, 11, 8);
        result.BorderThickness = new(3, 0, 0, 0);
        result.BorderBrush = selectedScope == scope.ID ? Jade : Brushes.Transparent;
        if (selectedScope == scope.ID) result.Background = new SolidColorBrush(Tone("AccentBrush").Color, .13);
        // A shelf is known to exist before its file count is available.
        var counts = scope.Sections.Select(s => s.Load != null ? s.ShortTitle : $"{s.ShortTitle} {s.Files.Length}");
        var caption = string.IsNullOrEmpty(scope.Summary) ? scope.Title : $"{scope.Title}   {scope.Summary}";
        return Tip(result, caption + "\n" + string.Join("   ·   ", counts));
    }

    Control NavigationRow(NavRow row)
    {
        var source = row.Source;
        if (row.Shelves > 0)
        {
            var icon = shelvesExpanded.Contains(source.ID) ? IconId.ChevronDown : IconId.ChevronRight;
            return Pad(Line(6, Icons.Create(icon, 12, Dim), Label(T($"仅有搁置文件  ·  {row.Shelves}",
                $"Shelved only  ·  {row.Shelves}"), Dim, 12)), 12, 7);
        }
        if (row.Scope is { } scope) return ScopeRow(scope, row.Depth);
        var more = Tool(IconId.More, T("工作副本操作", "Working copy actions"), () => { });
        more.Click += (_, _) => Popup(more, [
            Item(source.Provider.Menu, source.Manage),
            Item(T("刷新", "Refresh"), source.Refresh),
            Item(T("从我的变更移除", "Remove from My changes"), source.Remove)
        ]);
        var name = Label(source.Name, Ink, 14, true);
        bool nested = row.Depth > 0;
        bool multiple = source.Provider.MultipleScopes;
        if (multiple) name.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        else name.MaxWidth = Math.Max(97, navigation.Bounds.Width * .53);
        var kind = Label(source.Provider.Name, Jade, 11, true);
        var place = Label(source.Location, Dim, 12);
        if (!multiple) place.HorizontalAlignment = H.Right;
        var heading = multiple ? Columns("*,Auto,Auto", name, Pad(kind, 7, 0), more) :
            Columns("Auto,Auto,*,Auto", nested ? Line(5, Icons.Create(IconId.Module, 14, Dim), name) : name,
                Pad(kind, 7, 0), place, more);
        var panel = Stack(3, heading);
        if (nested) panel.Margin = new(Math.Min(6, row.Depth) * 16, 0, 0, 0);
        if (multiple && source.Location.Length > 0) panel.Children.Add(place);
        if (source.Status != null || source.P4SubmitMessage != null || source.Scopes.All(s => s.Empty))
            panel.Children.Add(Label(source.Status ?? source.P4SubmitMessage ?? T("没有本地变更", "No local changes"), source.Failed ? Yellow : Dim, 12));
        var group = Pad(panel, 10, 6);
        group.BorderBrush = Rule;
        if (!nested) group.BorderThickness = new(0, 1, 0, 0);
        return Tip(group, $"{source.Name}   {source.Location}\n{source.Detail}\n{source.Status}".TrimEnd());
    }

    void RenderNavigation()
    {
        var rows = new List<NavRow>();
        var byParent = sources.Values.ToLookup(s => s.ParentID != null && sources.ContainsKey(s.ParentID) ? s.ParentID : null);
        void AddSource(ChangeSource source, int depth)
        {
            rows.Add(new(source, depth));
            rows.AddRange(source.Scopes.Where(s => s.Count > 0).Select(s => new NavRow(source, depth + 1, s)));
            var shelves = source.Scopes.Where(s => s.ShelfOnly).ToArray();
            if (shelves.Length > 0)
            {
                rows.Add(new(source, depth + 1, Shelves: shelves.Length));
                if (shelvesExpanded.Contains(source.ID)) rows.AddRange(shelves.Select(s => new NavRow(source, depth + 2, s)));
            }
            foreach (var child in byParent[source.ID]) AddSource(child, depth + 1);
        }
        foreach (var source in byParent[null].OrderBy(s => s.Provider.MultipleScopes)) AddSource(source, 0);
        var viewer = navigation.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = viewer?.Offset;
        navigation.ItemsSource = rows;
        navigation.SelectedItem = rows.FirstOrDefault(r => r.Scope != null && r.Scope.ID == selectedScope);
        if (viewer != null && offset != null) viewer.Offset = offset.Value;
    }

    Task RefreshAll()
    {
        Task RefreshSources() => Task.WhenAll(tabs.Select(t => t.Refresh(false)).Concat(clients.Select(c => c.Refresh())));
        return InReview && ActiveReview is { } view ? view.RefreshPreview(RefreshSources) : RefreshSources();
    }

    void DisposeReview()
    {
        reviewLifetime.Cancel();
        foreach (var view in views.Values) view.Dispose();
        foreach (var client in clients) client.Dispose();
        if (perforce == null) HeronSourceControl.Perforce.P4TransportEnvironment.DisposeDefault();
        reviewLifetime.Dispose();
    }

    void RememberProjects()
    {
        if (!restoring) Settings.Set("review.git", tabs.Select(page => page.Primary.Folder));
    }
    void SavePins() => Settings.Set("review.pins", pins.Select(id => JsonSerializer.Serialize(id)));
    void RestorePins()
    {
        foreach (var value in Settings.GetStringList("review.pins"))
        {
            try
            {
                if (JsonSerializer.Deserialize<ScopeID>(value) is { } id && sources.ContainsKey(id.Source) && !pins.Contains(id))
                    pins.Add(id);
            }
            catch (JsonException) { }
        }
    }
}
