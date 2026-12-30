namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    internal static string SourceID(Root root) => SourceID(root.Folder);
    static string SourceID(string folder) => "git:" +
        (OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder);

    static ChangeProvider GitProvider => new("Git", IconId.Branch, Tr("git.changes.repository"),
        Tr("window.openGitRepository2"));

    internal ChangeSource GitSource(Root root)
    {
        var id = new ScopeID(SourceID(root));
        var entries = EntriesFor(root);
        var sections = new List<ChangeSection>();

        void Add(ChangeLayer key, Side side, Func<Entry, bool> include)
        {
            var files = entries.Where(include).Select(f =>
            {
                var kind = side == Side.Index || f.Change.Unstaged == ChangeKind.Unmodified
                    ? f.Change.Staged : f.Change.Unstaged;
                var conflict = f.Change.Conflict != null;
                return new ReviewFile(new(id, key, f.Path), f.Path, kind, token => ReadChange(f, side, token),
                    f.Change.IsSubmodule,
                    side == Side.Changelist ? null : () => StageFiles([f], side),
                    f.Change.IsSubmodule ? () => host.OpenReviewFolder(root.Resolve(f.Path)) :
                    conflict ? () => { host.ShowRepository(root); return ChangeDiff(f, side); } : null,
                    new(side == Side.Worktree ? f.Change.IndexOid : root.State.Branch.Oid,
                        side == Side.Index ? f.Change.IndexOid : null));
            }).ToArray();
            if (files.Length > 0) sections.Add(new(key, files));
        }

        Add(ChangeLayer.Conflict, Side.Changelist, f => f.Change.Conflict != null);
        if (staging)
        {
            Add(ChangeLayer.Index, Side.Index, IsStaged);
            Add(ChangeLayer.Worktree, Side.Worktree, IsWorking);
        }
        else Add(ChangeLayer.Local, Side.Changelist, f => f.Change.Conflict == null);

        var scope = new ChangeScope(id, Tr("git.changes.localChanges"), "", root.Name + " · " + root.Branch, [.. sections]);
        return new(id.Source, root.Name, GitProvider, root.Branch, root.Folder, [scope], () => Refresh(false),
            () => host.ShowRepository(root),
            () => root == Primary ? host.CloseProject(this) : ManageRoots(),
            root.HasStatus ? null : Tr("review.workingCopies.readingChanges"),
            ParentID: root.Superproject is { } parent ? SourceID(parent) : null);
    }

    async Task<Comparison> ReadChange(Entry file, Side side, CancellationToken token)
    {
        var root = file.Root;
        var path = file.Path;
        string left = side == Side.Worktree ? Tr("diff.staging.index") : "HEAD  " + ShortId(root.State.Branch.Oid);
        string right = side == Side.Index ? Tr("diff.staging.index") : Tr("p4.changes.workingTree");
        var local = side == Side.Index ? null : root.Resolve(path);
        if (file.Change.IsSubmodule)
        {
            var (before, after) = await Task.Run(() => ModuleVersions(file, side), token);
            token.ThrowIfCancellationRequested();
            return new(left, right, Viewer: ModuleComparison(root, path, before, after, left, right,
                () => host.OpenReviewFolder(root.Resolve(path))));
        }
        if (IsUnrealAsset(path))
        {
            var (before, after, _, _) = AssetVersions(file, side);
            var files = new AssetFiles();
            Comparison.AssetSide Materialize(AssetVersion? version, string name) =>
                new(files.Read(root, version, name), version?.Label, version == null ? null : root.Resolve(version.Path));
            (Comparison.AssetSide Left, Comparison.AssetSide Right) pair;
            try
            {
                pair = await Task.Run(() => (Materialize(before, "before"), Materialize(after, "after")), token);
            }
            catch
            {
                files.Dispose();
                throw;
            }
            return await Comparison.OpenAsset(Path.GetFileName(path), left, right, local, pair.Left, pair.Right, files, token);
        }
        var (original, current) = await Task.Run(() =>
            side == Side.Changelist ? LocalTexts(file) : StagingTexts(file, side), token);
        var bom = current.StartsWith('\uFEFF');
        return new(left, right, original.StartsWith('\uFEFF') ? original[1..] : original, bom ? current[1..] : current,
            local, CopyPath: () => Task.FromResult(root.Resolve(path)), Encoding: new System.Text.UTF8Encoding(bom, true));
    }
}
