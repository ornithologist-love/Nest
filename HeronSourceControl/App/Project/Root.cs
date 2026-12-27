namespace GitDeck.Desktop;

internal sealed class Root : IDisposable
{
    public readonly Repository Repo;
    public readonly string Folder;
    public readonly string? Superproject;
    public readonly string Name;
    public RepoStatus State { get; private set; } = new(new(null, null, null, 0, 0), [], RepositoryState.Normal);
    public BranchRef[] Branches { get; private set; } = [];
    public TagInfo[] Tags { get; private set; } = [];
    public StashEntry[] Stashes { get; private set; } = [];
    public Changelists Groups { get; private set; } = new("", []);
    public Submodule[] Modules { get; private set; } = [];
    public bool HasModule(string path) => Modules.Any(s => Paths.Equals(s.Path, path)) ||
        State.Changes.Any(c => c.IsSubmodule && Paths.Equals(c.Path, path));
    public string Branch => State.Branch.Head ?? ShortId(State.Branch.Oid);
    public string Key(string path) => Path.Combine(Folder, path);
    public string Resolve(string path)
    {
        var file = Path.GetFullPath(path, Folder);
        var relative = Path.GetRelativePath(Folder, file);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new IOException(T("文件不在该仓库内", "File is outside the repository"));
        return file;
    }

    public Root(Repository repo)
    {
        Repo = repo;
        Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Root()));
        if (repo.Superproject() is { } parent)
            Superproject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        Name = Path.GetFileName(Folder);
    }

    public bool HasStatus { get; private set; }
    public async Task<(bool Refs, bool Working)> Refresh(bool full, bool includeDetails, Action ready)
    {
        var (status, lists) = await Task.Run(Repo.WorkingState);
        var refsChanged = full || State.Branch != status.Branch || State.State != status.State;
        bool working = !HasStatus || refsChanged || !State.Changes.SequenceEqual(status.Changes) ||
            Groups.Active != lists.Active || Groups.Lists.Length != lists.Lists.Length ||
            Groups.Lists.Where((g, i) => g.Name != lists.Lists[i].Name || g.Comment != lists.Lists[i].Comment ||
                !g.Paths.SequenceEqual(lists.Lists[i].Paths)).Any();
        (State, Groups) = (status, lists);
        HasStatus = true;
        if (working && !disposed) ready();
        if (includeDetails && refsChanged && !disposed)
        {
            var (branches, tags, stashes) = await Task.Run(() => (Repo.Branches(), Repo.Tags(), Repo.Stashes()));
            (Branches, Tags, Stashes) = (branches, tags, stashes);
            if (File.Exists(Path.Combine(Folder, ".gitmodules")))
            {
                try { Modules = await Task.Run(Repo.Submodules); }
                catch (CoreException) { Modules = []; }
            }
            else Modules = [];
        }
        return (refsChanged, working);
    }

    FileSystemWatcher? watcher;
    readonly object gate = new();
    bool queued, refsDirty, disposed;
    public void Watch(Action<bool> changed)
    {
        if (watcher != null || disposed || !Settings.GetBool("watch", true)) return;
        var watch = new FileSystemWatcher(Folder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            InternalBufferSize = 65536,
        };
        void Event(string? name)
        {
            var path = name?.Replace('\\', '/') ?? "";
            var git = path.StartsWith(".git/", StringComparison.Ordinal);
            if (git && (path.EndsWith(".lock", StringComparison.Ordinal) || path.StartsWith(".git/objects/") ||
                path.StartsWith(".git/logs/") || path.StartsWith(".git/gitdeck/") || path.StartsWith(".git/modules/"))) return;
            lock (gate)
            {
                refsDirty |= name == null || (git && path != ".git/index");
                if (queued || disposed) return;
                queued = true;
            }
            _ = Task.Delay(650).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                bool full;
                lock (gate)
                {
                    if (disposed) return;
                    full = refsDirty;
                    queued = refsDirty = false;
                }
                changed(full);
            }), TaskScheduler.Default);
        }
        watch.Created += (_, e) => Event(e.Name);
        watch.Deleted += (_, e) => Event(e.Name);
        watch.Changed += (_, e) => Event(e.Name);
        watch.Renamed += (_, e) => { Event(e.OldName); Event(e.Name); };
        watch.Error += (_, _) => Event(null);
        watcher = watch;
        watch.EnableRaisingEvents = true;
    }
    public void StopWatching() { watcher?.Dispose(); watcher = null; }
    public void Dispose()
    {
        lock (gate) disposed = true;
        StopWatching();
        Repo.Dispose();
    }
}
