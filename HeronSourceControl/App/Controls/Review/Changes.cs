using HeronUAssetDiff;

namespace GitDeck.Desktop;

// A scope is one Git working tree or one changelist in a particular P4 client.
// A path can occur twice in a scope (index and disk, or opened and shelved).
internal sealed record ScopeID(string Source, int? Change = null);
internal enum ChangeLayer { Local, Index, Worktree, Conflict, Opened, Shelf }
internal sealed record FileID(ScopeID Scope, ChangeLayer Version, string Path);

internal sealed record ChangeProvider(string Name, IconId Icon, string Action, string Menu, bool MultipleScopes = false);

internal sealed record ChangeSource(string ID, string Name, ChangeProvider Provider, string Location, string Detail,
    ChangeScope[] Scopes, Func<Task> Refresh, Action? Manage, Func<Task>? Remove, string? Status = null, bool Failed = false,
    string? ParentID = null)
{
    internal P4WorkspaceRecord? P4Workspace { get; init; }
    internal string? P4SubmitMessage { get; init; }
    public bool Complete => Status == null;

    // A move only follows a live working file in the same source. A saved
    // version at the same path in a different changelist is unrelated.
    public ReviewFile? FindMoved(FileID file)
    {
        if (!Complete || file.Scope.Source != ID || !Provider.MultipleScopes || file.Version != ChangeLayer.Opened)
            return null;
        if (Scopes.Any(s => s.ID == file.Scope && s.Find(file) != null)) return null;
        return Scopes.SelectMany(s => s.Sections).Where(s => s.ID == file.Version)
            .SelectMany(s => s.Files).FirstOrDefault(f => f.ID.Path == file.Path);
    }
}

internal sealed record ChangeScope(ScopeID ID, string Title, string Summary, string TabTitle, ChangeSection[] Sections,
    string? Description = null, Func<ReviewFile[], Task<string?>>? OpenSubmit = null, Func<ReviewFile[], bool, Task>? Revert = null)
{
    public int Count { get; } = Sections.Where(s => !s.Shelf).SelectMany(s => s.Files)
        .Select(f => f.ID.Path).Distinct(StringComparer.Ordinal).Count();
    public bool ShelfOnly => Count == 0 && Sections.Any(s => s.Shelf);
    public bool Empty => Sections.Length == 0;

    public ChangeSection? Section(ChangeLayer layer) => Sections.FirstOrDefault(s => s.ID == layer);
    public ReviewFile? Find(FileID id) => id.Scope == ID ? Section(id.Version)?.Find(id.Path) : null;

    public ChangeSection? Alternate(FileID id) => id.Scope != ID ? null : id.Version switch
    {
        ChangeLayer.Index => Section(ChangeLayer.Worktree),
        ChangeLayer.Worktree => Section(ChangeLayer.Index),
        ChangeLayer.Opened => Section(ChangeLayer.Shelf),
        ChangeLayer.Shelf => Section(ChangeLayer.Opened),
        _ => null
    };

    // Changing the staging mode or resolving a conflict can move a Git
    // file to a new layer. Never substitute a shelf for a local edit.
    public ReviewFile? Replacement(FileID id) =>
        id.Scope != ID || id.Version is ChangeLayer.Shelf or ChangeLayer.Opened ? null :
        Sections.Select(s => s.Find(id.Path)).FirstOrDefault(f => f != null);
}

internal sealed record ChangeSection(ChangeLayer ID, ReviewFile[] Files, Func<Task>? Load = null,
    string? Status = null, bool Loading = false)
{
    public bool Shelf => ID == ChangeLayer.Shelf;
    public ReviewFile? Find(string path) => Array.Find(Files, f => f.ID.Path == path);
    public string Title => ID switch
    {
        ChangeLayer.Index => Tr("review.layer.stagedChanges"),
        ChangeLayer.Conflict => Tr("conflicts.title"),
        ChangeLayer.Opened => Tr("review.layer.opened"),
        ChangeLayer.Shelf => Tr("review.layer.shelved"),
        _ => Tr("commit.group.changes")
    };
    public string ShortTitle => ID switch
    {
        ChangeLayer.Index => Tr("review.layer.staged"),
        ChangeLayer.Worktree => Tr("review.layer.unstaged"),
        ChangeLayer.Local => Tr("branches.section.local"),
        _ => Title
    };
}

// A path and layer identify the tab. The two revisions tell it when its
// contents have changed without moving the file or changing its status.
internal readonly record struct FileRevisions(string? Before, string? After);

internal sealed record ReviewFile(FileID ID, string TreePath, ChangeKind Kind,
    Func<CancellationToken, Task<Comparison>> Read, bool Module = false,
    Func<Task>? Stage = null, Func<Task>? Open = null, FileRevisions Revisions = default)
{
    public string Name => Path.GetFileName(TreePath);
    public string SearchPath => ID.Version is ChangeLayer.Opened or ChangeLayer.Shelf && ID.Path.Contains('%')
        ? ID.Path + "\n" + P4ChangelistSource.DisplayPath(ID.Path) : ID.Path;
    public bool Conflict => ID.Version == ChangeLayer.Conflict;
    public bool Staged => ID.Version == ChangeLayer.Index;
}

// Text from both providers is displayed in the same viewer. The asset viewer owns
// its staged input for the entire lifetime of the tab, including history navigation.
internal sealed record Comparison(string Left, string Right, string? Before = null, string? After = null,
    string? LocalPath = null, Control? Viewer = null, IDisposable? Files = null,
    Func<Task<string>>? CopyPath = null, System.Text.Encoding? Encoding = null) : IDisposable
{
    internal readonly record struct AssetSide(string? Path, string? Label, string? Source = null);

    // Takes ownership of the materialized files, including cancellation during decoding.
    public static async Task<Comparison> OpenAsset(string title, string left, string right, string? local,
        AssetSide before, AssetSide after, IDisposable files, CancellationToken token,
        Action<DiffSessionView>? configure = null, bool image = false)
    {
        DiffSessionView? view = null;
        try
        {
            token.ThrowIfCancellationRequested();
            view = new DiffSessionView();
            view.UseSidePeekLayout();
            view.LockRevisionInputs(before.Source, after.Source);
            await view.OpenFilesAsync(before.Path, after.Path, before.Label, after.Label, title,
                compareMissingSide: true, cancellationToken: token, image: image);
            token.ThrowIfCancellationRequested();
            configure?.Invoke(view);
            return new(left, right, LocalPath: local, Viewer: view, Files: files);
        }
        catch
        {
            Release(view, files);
            throw;
        }
    }

    public void Dispose() => Release(Viewer, Files);

    static void Release(Control? viewer, IDisposable? files)
    {
        if (viewer is DiffSessionView asset && files != null)
            asset.ReleaseFilesWhenIdle(files);
        else files?.Dispose();
        (viewer as IDisposable)?.Dispose();
    }
}
