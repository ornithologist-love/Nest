namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    readonly List<P4Changes> clients = [];
    readonly CancellationTokenSource reviewLifetime = new();
    bool restoring;
    WorkingCopies review = null!;
    ScopeID? ActiveID => review.ActiveID;
    ChangeReview? ActiveReview => review.ActiveReview;
    Task RefreshAll() => review.RefreshAll();

    void BuildReview()
    {
        addSource.Click += (_, _) => Popup(addSource, ProjectMenu());
        review = new WorkingCopies(this,
            () => Task.WhenAll(tabs.Select(t => t.Refresh(false)).Concat(clients.Select(c => c.Refresh()))),
            NavigateP4Async, (items, choices) => FileTabs.Strip(this, items, choices));
        review.SelectionChangedByUser += RebuildHeader;
        Activated += (_, _) =>
        {
            if (InPerforce) perforce?.OnActivated();
            if (!InReview) return;
            ActiveReview?.CheckFile();
            foreach (var client in clients)
                _ = client.OnActivated();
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
        var first = review.EmptyBoard;
        if (first && current == null && !InPerforce) main.Child = review;
        review.ReviewChanged(source);
        if (first || current == null) RebuildHeader();
    }

    internal void ForgetRoot(Root root) => RemoveSource(WorkspaceView.SourceID(root));
    internal IEnumerable<string> DirtyPaths => review.DirtyPaths
        .Concat(p4Editors.Values.SelectMany(editor => editor.DirtyPaths)).Concat(tabs.SelectMany(t => t.DirtyPaths));
    internal bool EditingFile(string path) => DirtyPaths.Contains(path, Paths);

    internal Task<bool> ConfirmReviewEdits(string? source = null) => review.ConfirmReviewEdits(source);

    void RemoveSource(string key)
    {
        review.RemoveSource(key);
        if (review.EmptyBoard && InReview) main.Child = Welcome();
        RebuildHeader();
    }

    public void ShowHome()
    {
        HideDropdown();
        foreach (var client in clients) _ = client.Refresh();
        current = null;
        main.Child = review.EmptyBoard ? Welcome() : review;
        review.ShowSelection();
        RebuildHeader();
    }

    internal void OpenPendingReview(HeronUAssetDiff.PendingSnapshot snapshot, int number, HeronUAssetDiff.PendingFileItem? file)
    {
        var key = P4Changes.Key(snapshot.Workspace);
        var client = clients.FirstOrDefault(c => c.ID == key);
        if (client == null) clients.Add(client = CreateClient(snapshot.Workspace));
        client.UseSnapshot(snapshot);
        current = null;
        main.Child = review;
        review.OpenPendingReview(snapshot, number, file);
        RebuildHeader();
    }

    public async Task OpenReviewFolder(string path)
    {
        if (!Directory.Exists(Path.Combine(path, ".git")) && !File.Exists(Path.Combine(path, ".git")))
            throw new IOException(Tr("repo.submoduleIsNotInitialized"));
        await Open(path);
    }

    void DisposeReview()
    {
        reviewLifetime.Cancel();
        review.Dispose();
        foreach (var client in clients) client.Dispose();
        reviewLifetime.Dispose();
    }

    void RememberProjects()
    {
        if (!restoring) Settings.Set("review.git", tabs.Select(page => page.Primary.Folder));
    }
}
