using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    // A null side means the file did not exist. A null revision reads the worktree,
    // while an empty revision is Git's stage-zero index syntax (:path).
    sealed record AssetVersion(string Path, string? Revision, string Label);

    static bool IsUnrealAsset(string path) =>
        path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase);

    public bool HandleAssetShortcut(KeyEventArgs e) =>
        activeDoc?.View is DiffSessionView view && view.HandleShortcut(e);

    Task ShowAssetChange(Entry file, Side side)
    {
        var (before, after, id, suffix) = AssetVersions(file, side);
        return ShowAsset(file.Root, id + ":" + file.Path, Path.GetFileName(file.Path) + " · " + suffix, before, after);
    }

    static (AssetVersion? Before, AssetVersion? After, string ID, string Suffix) AssetVersions(Entry file, Side side)
    {
        var root = file.Root;
        var change = file.Change;
        var path = file.Path;
        string index = T("暂存区", "Index"), worktree = T("工作区", "Working tree");
        AssetVersion? before, after;
        string id, suffix;
        if (side == Side.Worktree)
        {
            id = "worktree";
            suffix = T("更改", "Changes");
            var old = change.Unstaged is ChangeKind.Renamed or ChangeKind.Copied ? change.OrigPath : null;
            before = change.Unstaged is ChangeKind.Added or ChangeKind.Untracked ? null : new(old ?? path, "", index);
            after = change.Unstaged == ChangeKind.Deleted ? null : new(path, null, worktree);
        }
        else
        {
            bool staged = side == Side.Index;
            id = staged ? "index" : "local";
            suffix = staged ? T("已暂存", "Staged") : worktree;
            var head = root.State.Branch.Oid;
            before = head == null || change.Staged == ChangeKind.Added || change.IsUntracked()
                ? null : new(change.OrigPath ?? path, head, "HEAD " + ShortId(head));
            after = staged
                ? change.Staged == ChangeKind.Deleted ? null : new(path, "", index)
                : change.IsDeleted() ? null : new(path, null, worktree);
        }
        return (before, after, id, suffix);
    }

    async Task ShowAsset(Root root, string id, string title, AssetVersion? before, AssetVersion? after,
        string? revisionHash = null, bool inspect = false)
    {
        if (disposed || root != Target) return;
        if (FindDoc(root, id) is { } existing && (existing.Loading || revisionHash != null))
        {
            SelectDocument(existing);
            return;
        }
        var doc = new Document(root, id, title, Pad(Label(T("正在读取资产…", "Reading asset…"), Dim), 14, 12))
            { Loading = true, RevisionHash = revisionHash, IconPath = after?.Path ?? before?.Path ?? title };
        Put(doc);
        var files = new AssetFiles();
        var transferred = false;
        try
        {
            var (left, right) = await Task.Run(() =>
            {
                var left = files.Read(root, before, "before");
                return (left, inspect ? left : files.Read(root, after, "after"));
            });
            if (disposed || !openDocs.Contains(doc)) return;
            var view = new DiffSessionView();
            view.LockRevisionInputs(before == null ? null : root.Resolve(before.Path),
                after == null ? null : root.Resolve(after.Path));
            doc.AssetFiles = files;
            transferred = true;
            doc.View = view;
            if (activeDoc == doc) SelectDocument(doc);
            await view.OpenFilesAsync(left, right, before?.Label, after?.Label, title,
                compareMissingSide: true, inspect: inspect);
        }
        catch (Exception error)
        {
            if (disposed || !openDocs.Contains(doc)) return;
            doc.Dispose();
            doc.View = Pad(Wrap(L10n.Message(error), Yellow), 14, 12);
            if (activeDoc == doc) SelectDocument(doc);
        }
        finally
        {
            doc.Loading = false;
            if (!transferred) files.Dispose();
        }
    }

    sealed class AssetFiles : IDisposable
    {
        DirectoryInfo? directory;
        string? lfsDirectory;

        string TemporaryFile(string name, string path)
        {
            directory ??= Directory.CreateTempSubdirectory("HeronSourceControl-");
            return Path.Combine(directory.CreateSubdirectory(name).FullName, Path.GetFileName(path));
        }

        public string? Read(Root root, AssetVersion? side, string name)
        {
            if (side == null) return null;
            string path;
            if (side.Revision == null) path = root.Resolve(side.Path);
            else
            {
                path = TemporaryFile(name, side.Path);
                root.Repo.ExportBlob(side.Revision, side.Path, path);
            }

            // Resolve pointers only from the local cache. Never run filters or fetch on click.
            using var stream = File.OpenRead(path);
            if (stream.Length > 1024) return path;
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() != "version https://git-lfs.github.com/spec/v1") return path;
            var fields = reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var oid = fields.FirstOrDefault(f => f.StartsWith("oid sha256:", StringComparison.Ordinal))?["oid sha256:".Length..];
            var size = fields.FirstOrDefault(f => f.StartsWith("size ", StringComparison.Ordinal))?[5..];
            if (oid?.Length != 64 || !oid.All(char.IsAsciiHexDigit) || !long.TryParse(size, out var length) || length < 0)
                throw new IOException(T($"{side.Label} 的 Git LFS 指针无效。", $"Invalid Git LFS pointer in {side.Label}."));
            oid = oid.ToLowerInvariant();
            lfsDirectory ??= root.Repo.LfsObjectDirectory();
            var cached = lfsDirectory == null ? null : Path.Combine(lfsDirectory, oid[..2], oid[2..4], oid);
            if (!File.Exists(cached))
                throw new IOException(T($"{side.Label} 缺少本地 Git LFS 对象。请用 Git LFS 获取这个版本后重新打开。", $"Missing local LFS object for {side.Label}. Fetch this revision with Git LFS and reopen it."));
            var copy = TemporaryFile(name + "-lfs", side.Path);
            using var source = File.OpenRead(cached);
            if (source.Length != length || !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)).Equals(oid, StringComparison.OrdinalIgnoreCase))
                throw new IOException(T($"{side.Label} 的 Git LFS 内容校验失败。", $"Git LFS content check failed for {side.Label}."));
            source.Position = 0;
            using var destination = new FileStream(copy, FileMode.CreateNew, FileAccess.Write);
            source.CopyTo(destination);
            return copy;
        }

        public void Dispose()
        {
            if (directory == null) return;
            try { directory.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
            directory = null;
        }
    }
}
